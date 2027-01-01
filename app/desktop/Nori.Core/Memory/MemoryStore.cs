using System.Buffers;
using System.Globalization;
using System.Numerics.Tensors;
using Microsoft.Data.Sqlite;
using Nori.Core.Data;
using Nori.Core.Embedding;

namespace Nori.Core.Memory;

/// <summary>记忆数据模型。</summary>
public sealed record MemoryItem
{
	public required long Id { get; init; }
	public required string Type { get; init; }
	public required string Content { get; init; }
	public required double Importance { get; init; }
	public required string Source { get; init; }
	public string? Tags { get; init; }
	/// <summary>旧版 JSON 向量兼容字段，新写入优先使用 EmbeddingBlob。</summary>
	public string? Embedding { get; init; }
	/// <summary>Float32 little-endian 向量存储。</summary>
	public byte[]? EmbeddingBlob { get; init; }
	public required string CreatedAt { get; init; }
	public required string UpdatedAt { get; init; }
	public string Kind { get; init; } = "general";
	public string? CanonicalSummary { get; init; }
	public string? PersonaSummary { get; init; }
	public double Confidence { get; init; } = 0.8;
	public string Status { get; init; } = "active";
	public int AccessCount { get; init; }
	public int ReinforcementCount { get; init; }
	public string? LastAccessedAt { get; init; }
	public string? LastReinforcedAt { get; init; }
	public double? TtlDays { get; init; }
	public string? ExpiresAt { get; init; }
	public long? SupersededBy { get; init; }
	public string? EmbeddingFingerprint { get; init; }

	/// <summary>解析 BLOB 或旧 JSON 向量数组。</summary>
	public float[]? GetVector()
	{
		if (!string.IsNullOrWhiteSpace(Embedding) && EmbeddingVectorCodec.TryDecodeJson(Embedding, out float[] legacy)) return legacy;
		return EmbeddingBlob is {Length: > 0} && EmbeddingVectorCodec.TryDecode(EmbeddingBlob, out float[] vector) ? vector : null;
	}
}

/// <summary>语义检索匹配结果。</summary>
public sealed record MemorySearchResult
{
	public required MemoryItem Item { get; init; }
	public required double Similarity { get; init; }
	public required double Score { get; init; }
}

/// <summary>
/// SQLite 记忆存储兼容层。
/// 旧的 MemoryStore API 保留给桥接等调用方；所有新增聚合写入在这里统一维护 Atom、Source 与 FTS。
/// </summary>
public sealed class MemoryStore
{
	public const int DefaultSemanticCandidateLimit = 100000;
	private const int MaxBatchIds = 500;

	private readonly NoriDatabase _database;
	private readonly int _semanticCandidateLimit;
	private bool _ftsAvailable;

	public MemoryStore(
		NoriDatabase database,
		int semanticCandidateLimit = DefaultSemanticCandidateLimit)
	{
		if (semanticCandidateLimit <= 0) throw new ArgumentOutOfRangeException(nameof(semanticCandidateLimit));
		_database = database;
		_semanticCandidateLimit = semanticCandidateLimit;
		InitializeFts();
	}

	/// <summary>当前 SQLite 是否提供可用的 FTS5 索引。</summary>
	public bool IsFtsAvailable => _ftsAvailable;

	/// <summary>以一个事务写入 Memory、默认 Atom 和 Source 聚合。</summary>
	public MemoryItem AddAggregate(
		string type,
		string content,
		double importance = 0.5,
		string source = "chat",
		string? tags = null,
		string? embedding = null,
		MemoryKind kind = MemoryKind.General,
		string? canonicalSummary = null,
		string? personaSummary = null,
		double confidence = 0.8,
		double? ttlDays = null,
		string? expiresAt = null,
		string? embeddingFingerprint = null,
		IReadOnlyList<MemorySource>? sources = null)
	{
		ValidateScore(importance, nameof(importance));
		ValidateScore(confidence, nameof(confidence));
		string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
		string storageKind = kind == MemoryKind.General ? MemoryKindExtensions.Parse(type).ToStorage() : kind.ToStorage();
		(string? Legacy, byte[]? Blob) embeddingStorage = PrepareEmbedding(embedding);
		long id = _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand memory = connection.CreateCommand();
			memory.Transaction = transaction;
			memory.CommandText = """
				INSERT INTO memories
					(type, content, importance, source, tags, embedding, embedding_blob, created_at, updated_at,
					 kind, canonical_summary, persona_summary, confidence, status, ttl_days, expires_at, embedding_fingerprint)
				VALUES ($type, $content, $importance, $source, $tags, $embedding, $embedding_blob, $created_at, $updated_at,
					 $kind, $canonical_summary, $persona_summary, $confidence, 'active', $ttl_days, $expires_at, $embedding_fingerprint);
				SELECT last_insert_rowid();
				""";
			AddParameter(memory, "$type", type);
			AddParameter(memory, "$content", content);
			AddParameter(memory, "$importance", importance);
			AddParameter(memory, "$source", source);
			AddParameter(memory, "$tags", tags);
			AddParameter(memory, "$embedding", embeddingStorage.Legacy);
			AddParameter(memory, "$embedding_blob", embeddingStorage.Blob);
			AddParameter(memory, "$created_at", now);
			AddParameter(memory, "$updated_at", now);
			AddParameter(memory, "$kind", storageKind);
			AddParameter(memory, "$canonical_summary", canonicalSummary ?? content);
			AddParameter(memory, "$persona_summary", personaSummary ?? content);
			AddParameter(memory, "$confidence", confidence);
			AddParameter(memory, "$ttl_days", ttlDays);
			AddParameter(memory, "$expires_at", expiresAt);
			AddParameter(memory, "$embedding_fingerprint", embeddingFingerprint);
			long memoryId = Convert.ToInt64(memory.ExecuteScalar(), CultureInfo.InvariantCulture);

			using SqliteCommand atom = connection.CreateCommand();
			atom.Transaction = transaction;
			atom.CommandText = """
				INSERT INTO memory_atoms
					(parent_memory_id, atom_type, content, importance, confidence, status, created_at, ttl_days, expires_at)
				VALUES ($parent, $kind, $content, $importance, $confidence, 'active', $created, $ttl, $expires);
				SELECT last_insert_rowid();
				""";
			AddParameter(atom, "$parent", memoryId);
			AddParameter(atom, "$kind", storageKind);
			AddParameter(atom, "$content", canonicalSummary ?? content);
			AddParameter(atom, "$importance", importance);
			AddParameter(atom, "$confidence", confidence);
			AddParameter(atom, "$created", now);
			AddParameter(atom, "$ttl", ttlDays);
			AddParameter(atom, "$expires", expiresAt);
			long atomId = Convert.ToInt64(atom.ExecuteScalar(), CultureInfo.InvariantCulture);

			if (sources is not null)
			{
				using SqliteCommand sourceCommand = connection.CreateCommand();
				sourceCommand.Transaction = transaction;
				sourceCommand.CommandText = "INSERT INTO memory_sources(memory_id, role, content, message_time, sequence) VALUES ($memory, $role, $content, $time, $sequence)";
				SqliteParameter memoryParameter = sourceCommand.Parameters.Add("$memory", SqliteType.Integer);
				SqliteParameter roleParameter = sourceCommand.Parameters.Add("$role", SqliteType.Text);
				SqliteParameter contentParameter = sourceCommand.Parameters.Add("$content", SqliteType.Text);
				SqliteParameter timeParameter = sourceCommand.Parameters.Add("$time", SqliteType.Text);
				SqliteParameter sequenceParameter = sourceCommand.Parameters.Add("$sequence", SqliteType.Integer);
				memoryParameter.Value = memoryId;
				foreach (MemorySource sourceRow in sources)
				{
					roleParameter.Value = sourceRow.Role;
					contentParameter.Value = sourceRow.Content;
					timeParameter.Value = (object?)sourceRow.MessageTime ?? DBNull.Value;
					sequenceParameter.Value = sourceRow.Sequence;
					sourceCommand.ExecuteNonQuery();
				}
			}
			RefreshMemoryIndex(connection, transaction, memoryId);
			RefreshAtomIndex(connection, transaction, atomId);
			transaction.Commit();
			return memoryId;
		});

		return new MemoryItem
		{
			Id = id, Type = type, Content = content, Importance = importance, Source = source, Tags = tags,
			Embedding = embedding, EmbeddingBlob = embeddingStorage.Blob, CreatedAt = now, UpdatedAt = now, Kind = storageKind,
			CanonicalSummary = canonicalSummary ?? content, PersonaSummary = personaSummary ?? content,
			Confidence = confidence, Status = "active", TtlDays = ttlDays, ExpiresAt = expiresAt,
			EmbeddingFingerprint = embeddingFingerprint,
		};
	}

	/// <summary>直接创建一个事实原子。</summary>
	public MemoryAtom AddAtom(
		long parentMemoryId,
		MemoryKind kind,
		string content,
		double importance = 0.5,
		double confidence = 0.8,
		double? ttlDays = null,
		string? expiresAt = null,
		string? entities = null)
	{
		ValidateScore(importance, nameof(importance));
		ValidateScore(confidence, nameof(confidence));
		string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
		return _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = """
				INSERT INTO memory_atoms
					(parent_memory_id, atom_type, content, importance, confidence, status, created_at, ttl_days, expires_at, entities)
				VALUES ($parent, $kind, $content, $importance, $confidence, 'active', $created, $ttl, $expires, $entities);
				SELECT last_insert_rowid();
				""";
			AddParameter(command, "$parent", parentMemoryId);
			AddParameter(command, "$kind", kind.ToStorage());
			AddParameter(command, "$content", content);
			AddParameter(command, "$importance", importance);
			AddParameter(command, "$confidence", confidence);
			AddParameter(command, "$created", now);
			AddParameter(command, "$ttl", ttlDays);
			AddParameter(command, "$expires", expiresAt);
			AddParameter(command, "$entities", entities);
			long id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
			RefreshAtomIndex(connection, transaction, id);
			transaction.Commit();
			return new MemoryAtom
			{
				Id = id,
				ParentMemoryId = parentMemoryId,
				AtomType = kind.ToStorage(),
				Content = content,
				Importance = importance,
				Confidence = confidence,
				Status = MemoryStatus.Active,
				CreatedAt = now,
				TtlDays = ttlDays,
				ExpiresAt = expiresAt,
				Entities = entities,
			};
		});
	}

	/// <summary>同步默认 Atom，避免编辑父记忆后旧摘要继续参与召回。</summary>
	public bool UpdateAtom(long atomId, string content, MemoryKind kind, double? importance = null, double? confidence = null)
	{
		return _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memory_atoms SET content = $content, atom_type = $kind, importance = COALESCE($importance, importance), confidence = COALESCE($confidence, confidence) WHERE id = $id";
			AddParameter(command, "$id", atomId);
			AddParameter(command, "$content", content);
			AddParameter(command, "$kind", kind.ToStorage());
			AddParameter(command, "$importance", importance);
			AddParameter(command, "$confidence", confidence);
			bool updated = command.ExecuteNonQuery() > 0;
			if (updated) RefreshAtomIndex(connection, transaction, atomId);
			transaction.Commit();
			return updated;
		});
	}

	/// <summary>在一个事务中批量写回向量，并用 updated_at 防止覆盖新内容。</summary>
	public int UpdateEmbeddings(IReadOnlyList<MemoryEmbeddingUpdate> updates, string fingerprint)
	{
		if (updates.Count == 0) return 0;
		return _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memories SET embedding = NULL, embedding_blob = $embedding_blob, embedding_fingerprint = $fingerprint WHERE id = $id AND updated_at = $updated_at AND status IN ('active', 'dormant')";
			SqliteParameter idParameter = command.Parameters.Add("$id", SqliteType.Integer);
			SqliteParameter updatedAtParameter = command.Parameters.Add("$updated_at", SqliteType.Text);
			SqliteParameter embeddingParameter = command.Parameters.Add("$embedding_blob", SqliteType.Blob);
			SqliteParameter fingerprintParameter = command.Parameters.Add("$fingerprint", SqliteType.Text);
			fingerprintParameter.Value = fingerprint;
			int count = 0;
			foreach (MemoryEmbeddingUpdate update in updates)
			{
				if (update.Vector.Length == 0 || !IsFiniteVector(update.Vector)) continue;
				idParameter.Value = update.Id;
				updatedAtParameter.Value = update.UpdatedAt;
				embeddingParameter.Value = EmbeddingVectorCodec.Encode(update.Vector);
				count += command.ExecuteNonQuery();
			}
			transaction.Commit();
			return count;
		});
	}

	/// <summary>按重要度和时间读取记忆；兼容旧设置页的全量接口。</summary>
	public IReadOnlyList<MemoryItem> GetAll(int limit = 100) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = SelectAllSql; // nosemgrep
		AddParameter(command, "$limit", Math.Max(0, limit));
		return ReadItems(command);
	});

	/// <summary>最近一次时间线查询实际装载的完整记忆行数，不含只读时间戳的候选。</summary>
	internal int TimelineItemMaterializations { get; private set; }

	/// <summary>
	/// 按创建时间分页读取时间线。
	/// 先只取编号和创建时间，筛完再装载当前页，避免把整库正文读进界面。
	/// </summary>
	public MemoryTimelinePage QueryTimeline(MemoryTimelineQuery query, TimeZoneInfo zone, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(query);
		ArgumentNullException.ThrowIfNull(zone);
		MemoryTimelineQuery normalized = query.Normalize();
		cancellationToken.ThrowIfCancellationRequested();
		try
		{
			return _database.Locked(connection => QueryTimelineLocked(connection, normalized, zone, cancellationToken));
		}
		catch (SqliteException exception) when (cancellationToken.IsCancellationRequested && exception.SqliteErrorCode == 9)
		{
			throw new OperationCanceledException("记忆时间线读取已取消", exception, cancellationToken);
		}
	}

	/// <summary>读取一条时间线详情。没有这条记忆时返回 null，不编造相关内容。</summary>
	public MemoryTimelineDetail? GetTimelineDetail(long id, TimeZoneInfo zone, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(zone);
		cancellationToken.ThrowIfCancellationRequested();
		try
		{
			return _database.Locked(connection => ReadTimelineDetail(connection, id, zone, cancellationToken));
		}
		catch (SqliteException exception) when (cancellationToken.IsCancellationRequested && exception.SqliteErrorCode == 9)
		{
			throw new OperationCanceledException("记忆时间线读取已取消", exception, cancellationToken);
		}
	}

	private MemoryTimelinePage QueryTimelineLocked(SqliteConnection connection, MemoryTimelineQuery query, TimeZoneInfo zone, CancellationToken cancellationToken)
	{
		TimelineItemMaterializations = 0;
		List<TimelineCandidate> candidates = [];
		using (SqliteCommand command = connection.CreateCommand())
		{
			command.CommandText = """
				SELECT id, created_at FROM memories
				WHERE ($kind IS NULL OR kind = $kind)
				  AND (
				      $activity = 'all'
				      OR ($activity = 'archived' AND status = 'archived')
				      OR ($activity = 'active' AND ifnull(status, '') <> 'archived')
				  )
				  AND (
				      $keyword = ''
				      OR lower(content) LIKE lower($pattern) ESCAPE '\'
				      OR lower(ifnull(canonical_summary, '')) LIKE lower($pattern) ESCAPE '\'
				      OR lower(ifnull(persona_summary, '')) LIKE lower($pattern) ESCAPE '\'
				      OR lower(ifnull(tags, '')) LIKE lower($pattern) ESCAPE '\'
				  )
				""";
			AddParameter(command, "$kind", query.Kind);
			AddParameter(command, "$activity", query.Activity switch
			{
				MemoryTimelineActivity.Active => "active",
				MemoryTimelineActivity.Archived => "archived",
				_ => "all",
			});
			AddParameter(command, "$keyword", query.Keyword ?? "");
			AddParameter(command, "$pattern", TimelineLikePattern(query.Keyword));
			using CancellationTokenRegistration registration = cancellationToken.Register(static state => CancelTimelineCommand(state), command);
			using SqliteDataReader reader = command.ExecuteReader();
			while (reader.Read())
			{
				if ((candidates.Count & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
				long id = reader.GetInt64(0);
				string createdAt = reader.IsDBNull(1) ? "" : reader.GetString(1);
				MemoryCreatedStamp created = MemoryTimelineTime.Classify(createdAt, zone);
				if (!MemoryTimelineTime.InRange(created, query.From, query.To)) continue;
				candidates.Add(new TimelineCandidate(id, created));
			}
		}
		cancellationToken.ThrowIfCancellationRequested();
		candidates.Sort(static (left, right) => MemoryTimelineTime.Compare(left.Created, left.Id, right.Created, right.Id));
		int total = candidates.Count;
		if (query.Offset >= total || query.Limit == 0)
			return new MemoryTimelinePage { Items = [], Total = total, Limit = query.Limit, Offset = query.Offset };
		int count = Math.Min(query.Limit, total - query.Offset);
		long[] ids = new long[count];
		MemoryCreatedStamp[] stamps = new MemoryCreatedStamp[count];
		for (int index = 0; index < count; index++)
		{
			TimelineCandidate candidate = candidates[query.Offset + index];
			ids[index] = candidate.Id;
			stamps[index] = candidate.Created;
		}
		Dictionary<long, MemoryItem> items = ReadItemsByIds(connection, ids, cancellationToken);
		TimelineItemMaterializations = items.Count;
		List<MemoryTimelineEntry> page = new(count);
		foreach (int index in Enumerable.Range(0, count))
		{
			if (!items.TryGetValue(ids[index], out MemoryItem? item)) continue;
			page.Add(new MemoryTimelineEntry { Item = item, Created = stamps[index] });
		}
		return new MemoryTimelinePage { Items = page, Total = total, Limit = query.Limit, Offset = query.Offset };
	}

	private MemoryTimelineDetail? ReadTimelineDetail(SqliteConnection connection, long id, TimeZoneInfo zone, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = SelectByIdSql; // nosemgrep
		AddParameter(command, "$id", id);
		using CancellationTokenRegistration registration = cancellationToken.Register(static state => CancelTimelineCommand(state), command);
		MemoryItem? item;
		using (SqliteDataReader reader = command.ExecuteReader())
		{
			if (!reader.Read()) return null;
			item = ReadRow(reader);
		}
		List<MemorySource> sources = [];
		using (SqliteCommand sourceCommand = connection.CreateCommand())
		{
			sourceCommand.CommandText = "SELECT id, memory_id, role, content, message_time, sequence FROM memory_sources WHERE memory_id = $id ORDER BY sequence ASC, id ASC";
			AddParameter(sourceCommand, "$id", id);
			using SqliteDataReader reader = sourceCommand.ExecuteReader();
			while (reader.Read())
			{
				sources.Add(new MemorySource
				{
					Id = reader.GetInt64(0),
					MemoryId = reader.GetInt64(1),
					Role = reader.GetString(2),
					Content = reader.GetString(3),
					MessageTime = reader.IsDBNull(4) ? null : reader.GetString(4),
					Sequence = reader.GetInt32(5),
				});
			}
		}
		List<MemoryTimelineRelation> related = [];
		bool truncated = false;
		if (item.SupersededBy is long successor && successor != item.Id)
			related.Add(ReadRelation(connection, successor, "superseded-by") ?? UnresolvedRelation(successor, "superseded-by"));
		using (SqliteCommand previous = connection.CreateCommand())
		{
			previous.CommandText = """
				SELECT id, content, canonical_summary, kind, status, created_at
				FROM memories
				WHERE superseded_by = $id AND id <> $id
				ORDER BY id DESC
				LIMIT 21
				""";
			AddParameter(previous, "$id", id);
			using SqliteDataReader reader = previous.ExecuteReader();
			while (reader.Read())
			{
				if (related.Count(item => item.Link == "supersedes") == 20)
				{
					truncated = true;
					break;
				}
				related.Add(ReadRelationRow(reader, "supersedes"));
			}
		}
		return new MemoryTimelineDetail
		{
			Item = item,
			Created = MemoryTimelineTime.Classify(item.CreatedAt, zone),
			Updated = MemoryTimelineTime.Classify(item.UpdatedAt, zone),
			Sources = sources,
			Related = related,
			RelatedTruncated = truncated,
		};
	}

	private static MemoryTimelineRelation? ReadRelation(SqliteConnection connection, long id, string link)
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = "SELECT id, content, canonical_summary, kind, status, created_at FROM memories WHERE id = $id";
		AddParameter(command, "$id", id);
		using SqliteDataReader reader = command.ExecuteReader();
		return reader.Read() ? ReadRelationRow(reader, link) : null;
	}

	private static MemoryTimelineRelation ReadRelationRow(SqliteDataReader reader, string link) => new()
	{
		Id = reader.GetInt64(0),
		Link = link,
		Resolved = true,
		Content = reader.IsDBNull(1) ? null : reader.GetString(1),
		CanonicalSummary = reader.IsDBNull(2) ? null : reader.GetString(2),
		Kind = reader.IsDBNull(3) ? null : reader.GetString(3),
		Status = reader.IsDBNull(4) ? null : reader.GetString(4),
		CreatedAt = reader.IsDBNull(5) ? null : reader.GetString(5),
	};

	private static MemoryTimelineRelation UnresolvedRelation(long id, string link) => new()
	{
		Id = id,
		Link = link,
		Resolved = false,
	};

	private Dictionary<long, MemoryItem> ReadItemsByIds(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken cancellationToken)
	{
		Dictionary<long, MemoryItem> result = [];
		if (ids.Count == 0) return result;
		cancellationToken.ThrowIfCancellationRequested();
		using SqliteCommand command = connection.CreateCommand();
		string[] names = new string[ids.Count];
		for (int index = 0; index < ids.Count; index++)
		{
			names[index] = "$page" + index.ToString(CultureInfo.InvariantCulture);
			AddParameter(command, names[index], ids[index]);
		}
		// 编号只来自上一查询，参数名由本方法生成。
		command.CommandText = BaseSelect + " WHERE id IN (" + string.Join(", ", names) + ")"; // nosemgrep
		foreach (MemoryItem item in ReadItems(command)) result[item.Id] = item;
		return result;
	}

	private static string TimelineLikePattern(string? keyword)
	{
		if (string.IsNullOrEmpty(keyword)) return "%";
		string escaped = keyword.Replace("\\", "\\\\", StringComparison.Ordinal)
			.Replace("%", "\\%", StringComparison.Ordinal)
			.Replace("_", "\\_", StringComparison.Ordinal);
		return "%" + escaped + "%";
	}

	private static void CancelTimelineCommand(object? state)
	{
		if (state is not SqliteCommand command) return;
		try { command.Cancel(); }
		catch (ObjectDisposedException) { }
	}

	private readonly record struct TimelineCandidate(long Id, MemoryCreatedStamp Created);

	/// <summary>按游标读取待嵌入记忆；传入 fingerprint 时也包含过期向量。</summary>
	public IReadOnlyList<MemoryItem> GetUnembedded(int limit = 100, long afterId = 0, string? fingerprint = null) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = SelectUnembeddedSql; // nosemgrep
		AddParameter(command, "$afterId", afterId);
		AddParameter(command, "$fingerprint", fingerprint);
		AddParameter(command, "$limit", Math.Max(1, limit));
		return ReadItems(command);
	});

	/// <summary>读取批量重嵌入所需的最小字段，避免先物化完整 MemoryItem。</summary>
	public IReadOnlyList<MemoryEmbeddingWorkItem> GetReembedWork(string fingerprint, int limit = 32, long afterId = 0, bool force = false) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = "SELECT id, updated_at, COALESCE(canonical_summary, content) FROM memories WHERE id > $afterId AND status IN ('active', 'dormant') AND ($force = 1 OR (embedding_blob IS NULL AND (embedding IS NULL OR embedding = '')) OR embedding_fingerprint IS NULL OR embedding_fingerprint <> $fingerprint) ORDER BY id ASC LIMIT $limit";
		AddParameter(command, "$afterId", afterId);
		AddParameter(command, "$force", force ? 1 : 0);
		AddParameter(command, "$fingerprint", fingerprint);
		AddParameter(command, "$limit", Math.Max(1, limit));
		using SqliteDataReader reader = command.ExecuteReader();
		List<MemoryEmbeddingWorkItem> result = [];
		while (reader.Read())
		{
			result.Add(new MemoryEmbeddingWorkItem
			{
				Id = reader.GetInt64(0),
				UpdatedAt = reader.GetString(1),
				Text = reader.GetString(2),
			});
		}
		return (IReadOnlyList<MemoryEmbeddingWorkItem>)result;
	});

	/// <summary>按 id 获取记忆。</summary>
	public MemoryItem? Get(long id) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = SelectByIdSql; // nosemgrep
		AddParameter(command, "$id", id);
		using SqliteDataReader reader = command.ExecuteReader();
		return reader.Read() ? ReadRow(reader) : null;
	});

	/// <summary>返回关键词检索的排序命中。</summary>
	public IReadOnlyList<RetrievalHit> SearchKeyword(string keyword, int limit = 20) =>
		SearchKeywordHits(keyword, limit, atoms: false).Hits;

	/// <summary>返回 Atom 的关键词检索命中。</summary>
	public IReadOnlyList<RetrievalHit> SearchAtomKeyword(string keyword, int limit = 10) =>
		SearchAtomHits(keyword, limit).Hits;

	/// <summary>同一次查询保留 Atom 排名及对应的父记忆排名，多个 Atom 可以命中同一父项。</summary>
	internal (List<RetrievalHit> Hits, List<RetrievalHit> ParentHits) SearchAtomHits(string keyword, int limit) =>
		SearchKeywordHits(keyword, limit, atoms: true);

	private (List<RetrievalHit> Hits, List<RetrievalHit> ParentHits) SearchKeywordHits(string keyword, int limit, bool atoms)
	{
		if (string.IsNullOrWhiteSpace(keyword) || limit <= 0) return ([], []);
		return _database.Locked(connection =>
		{
			using SqliteCommand command = connection.CreateCommand();
			AddParameter(command, "$limit", limit);
			if (_ftsAvailable)
			{
				command.CommandText = atoms
					? """
						WITH hits AS (
							SELECT CAST(memory_id AS INTEGER) AS id, bm25(memory_atoms_fts) AS score
							FROM memory_atoms_fts WHERE memory_atoms_fts MATCH $query ORDER BY score LIMIT $limit
						)
						SELECT hits.id, a.parent_memory_id FROM hits JOIN memory_atoms a ON a.id = hits.id
						ORDER BY hits.score
						"""
					: "SELECT CAST(memory_id AS INTEGER) FROM memories_fts WHERE memories_fts MATCH $query ORDER BY bm25(memories_fts) LIMIT $limit";
				AddParameter(command, "$query", $"\"{keyword.Replace("\"", "\"\"", StringComparison.Ordinal)}\"");
				try
				{
					var result = ReadHits(command, atoms);
					if (result.Hits.Count > 0) return result;
				}
				catch (SqliteException)
				{
					// 全文索引不可用时仍可通过原表检索。
				}
			}

			command.CommandText = atoms
				? """
					SELECT id, parent_memory_id FROM memory_atoms
					WHERE status IN ('active', 'dormant') AND content LIKE $pattern
					ORDER BY importance DESC, id DESC LIMIT $limit
					"""
				: """
					SELECT id FROM memories
					WHERE status IN ('active', 'dormant') AND (content LIKE $pattern OR canonical_summary LIKE $pattern OR persona_summary LIKE $pattern OR tags LIKE $pattern)
					ORDER BY importance DESC, id DESC LIMIT $limit
					""";
			AddParameter(command, "$pattern", $"%{keyword}%");
			return ReadHits(command, atoms);
		});
	}

	/// <summary>向量语义检索，只扫描轻量向量列，最后才物化 top-K 记忆。</summary>
	public IReadOnlyList<MemorySearchResult> SearchSemantic(
		float[] queryVector,
		int limit = 10,
		double minSimilarity = 0.25)
	{
		IReadOnlyList<RetrievalHit> ranked = SearchSemanticHits(queryVector, limit, minSimilarity);
		Dictionary<long, MemoryItem> items = GetMany(ranked);
		List<MemorySearchResult> results = new(ranked.Count);
		foreach (RetrievalHit hit in ranked)
		{
			if (items.TryGetValue(hit.MemoryId, out MemoryItem? item))
				results.Add(new MemorySearchResult {Item = item, Similarity = hit.Score, Score = hit.Score});
		}
		return results;
	}

	/// <summary>混合检索只需要向量排名，完整记忆在融合后统一读取。</summary>
	internal IReadOnlyList<RetrievalHit> SearchSemanticHits(float[] queryVector, int limit, double minSimilarity)
	{
		int take = Math.Max(0, limit);
		if (take == 0 || queryVector.Length == 0) return [];
		float[] queryBuffer = ArrayPool<float>.Shared.Rent(queryVector.Length);
		float[] vectorBuffer = ArrayPool<float>.Shared.Rent(queryVector.Length);
		queryVector.AsSpan().CopyTo(queryBuffer);
		List<(long Id, byte[] Blob)> legacyMigrations = [];
		PriorityQueue<long, (double Score, long Id)> heap = new();
		try
		{
			_database.Locked(connection =>
			{
				using SqliteCommand command = connection.CreateCommand();
				command.CommandText = "SELECT id, embedding_blob, embedding FROM memories WHERE status IN ('active', 'dormant') AND (embedding_blob IS NOT NULL OR (embedding IS NOT NULL AND embedding <> '')) ORDER BY importance DESC, id DESC LIMIT $limit";
				AddParameter(command, "$limit", _semanticCandidateLimit);
				using SqliteDataReader reader = command.ExecuteReader();
				while (reader.Read())
				{
					long id = reader.GetInt64(0);
					string? legacy = reader.IsDBNull(2) ? null : reader.GetString(2);
					int vectorLength = 0;
					bool decoded = !string.IsNullOrWhiteSpace(legacy)
						? EmbeddingVectorCodec.TryDecodeJson(legacy, vectorBuffer, out vectorLength)
						: !reader.IsDBNull(1) && EmbeddingVectorCodec.TryDecode(reader.GetFieldValue<byte[]>(1), vectorBuffer, out vectorLength);
					if (!decoded || vectorLength != queryVector.Length) continue;
					double similarity = CosineSimilarity(queryBuffer.AsSpan(0, queryVector.Length), vectorBuffer.AsSpan(0, vectorLength));
					if (!double.IsFinite(similarity) || similarity < minSimilarity) continue;
					if (legacy is not null) legacyMigrations.Add((id, EmbeddingVectorCodec.Encode(vectorBuffer.AsSpan(0, vectorLength))));
					if (heap.Count < take) heap.Enqueue(id, (similarity, id));
					else heap.EnqueueDequeue(id, (similarity, id));
				}
			});
		}
		finally
		{
			ArrayPool<float>.Shared.Return(vectorBuffer);
			ArrayPool<float>.Shared.Return(queryBuffer);
		}

		if (legacyMigrations.Count > 0) MigrateLegacyEmbeddings(legacyMigrations);
		// 最小堆从末位反填，按相似度、ID 降序排列。
		RetrievalHit[] ranked = new RetrievalHit[heap.Count];
		while (heap.TryDequeue(out long id, out var priority))
			ranked[heap.Count] = new RetrievalHit(id, priority.Score, heap.Count + 1);
		return ranked;
	}

	/// <summary>读取单个 Atom。</summary>
	public MemoryAtom? GetAtom(long id) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = "SELECT id, parent_memory_id, atom_type, content, importance, confidence, status, created_at, last_accessed_at, last_reinforced_at, ttl_days, expires_at, reinforcement_count, decay_type, entities, superseded_by FROM memory_atoms WHERE id = $id";
		AddParameter(command, "$id", id);
		using SqliteDataReader reader = command.ExecuteReader();
		return reader.Read() ? ReadAtom(reader) : null;
	});

	/// <summary>读取 Atom。</summary>
	public IReadOnlyList<MemoryAtom> GetAtoms(long? parentMemoryId = null, MemoryStatus? status = null, int limit = 100, int offset = 0) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		// 查询形态来自四个固定 SQL，筛选值始终使用参数。
		command.CommandText = (parentMemoryId is not null, status is not null) switch // nosemgrep
		{
			(false, false) => SelectAtomsSql,
			(true, false) => SelectAtomsByParentSql,
			(false, true) => SelectAtomsByStatusSql,
			(true, true) => SelectAtomsByParentAndStatusSql,
		};
		if (parentMemoryId is not null) AddParameter(command, "$parent", parentMemoryId.Value);
		if (status is not null) AddParameter(command, "$status", status.Value.ToStorage());
		AddParameter(command, "$limit", Math.Max(0, limit));
		AddParameter(command, "$offset", Math.Max(0, offset));
		using SqliteDataReader reader = command.ExecuteReader();
		List<MemoryAtom> result = [];
		while (reader.Read()) result.Add(ReadAtom(reader));
		return (IReadOnlyList<MemoryAtom>)result;
	});

	/// <summary>按父记忆批量读取 active Atom, 每个父项只取排序最高的指定数量。</summary>
	internal IReadOnlyList<MemoryAtom> GetActiveAtomsByParents(IReadOnlyList<long> parentMemoryIds, int perParentLimit)
	{
		long[] uniqueParentIds = parentMemoryIds.Distinct().ToArray();
		if (uniqueParentIds.Length == 0 || perParentLimit <= 0) return [];

		Dictionary<long, List<MemoryAtom>> grouped = [];
		_database.Locked(connection =>
		{
			foreach (long[] batch in uniqueParentIds.Chunk(MaxBatchIds))
			{
				string parameters = string.Join(", ", batch.Select((_, index) => $"$parent{index}"));
				using SqliteCommand command = connection.CreateCommand();
				command.CommandText = $"""
					WITH ranked_atoms AS (
						SELECT {AtomColumns},
							ROW_NUMBER() OVER (PARTITION BY parent_memory_id ORDER BY importance DESC, id DESC) AS parent_rank
						FROM memory_atoms
						WHERE parent_memory_id IN ({parameters}) AND status = $status
					)
					SELECT {AtomColumns} FROM ranked_atoms
					WHERE parent_rank <= $limit
					ORDER BY parent_memory_id, importance DESC, id DESC
					"""; // nosemgrep
				for (int index = 0; index < batch.Length; index++)
					AddParameter(command, $"$parent{index}", batch[index]);
				AddParameter(command, "$status", MemoryStatus.Active.ToStorage());
				AddParameter(command, "$limit", perParentLimit);
				using SqliteDataReader reader = command.ExecuteReader();
				while (reader.Read())
				{
					MemoryAtom atom = ReadAtom(reader);
					if (!grouped.TryGetValue(atom.ParentMemoryId, out List<MemoryAtom>? parentAtoms))
						grouped[atom.ParentMemoryId] = parentAtoms = [];
					parentAtoms.Add(atom);
				}
			}
		});

		List<MemoryAtom> result = [];
		foreach (long parentMemoryId in uniqueParentIds)
		{
			if (grouped.TryGetValue(parentMemoryId, out List<MemoryAtom>? parentAtoms)) result.AddRange(parentAtoms);
		}
		return result;
	}

	/// <summary>批量保存来源消息。</summary>
	public void AddSources(long memoryId, IReadOnlyList<MemorySource> sources)
	{
		if (sources.Count == 0) return;
		_database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "INSERT INTO memory_sources(memory_id, role, content, message_time, sequence) VALUES ($memory, $role, $content, $time, $sequence)";
			SqliteParameter memoryParameter = command.Parameters.Add("$memory", SqliteType.Integer);
			SqliteParameter roleParameter = command.Parameters.Add("$role", SqliteType.Text);
			SqliteParameter contentParameter = command.Parameters.Add("$content", SqliteType.Text);
			SqliteParameter timeParameter = command.Parameters.Add("$time", SqliteType.Text);
			SqliteParameter sequenceParameter = command.Parameters.Add("$sequence", SqliteType.Integer);
			memoryParameter.Value = memoryId;
			foreach (MemorySource source in sources)
			{
				roleParameter.Value = source.Role;
				contentParameter.Value = source.Content;
				timeParameter.Value = (object?)source.MessageTime ?? DBNull.Value;
				sequenceParameter.Value = source.Sequence;
				command.ExecuteNonQuery();
			}
			transaction.Commit();
		});
	}

	/// <summary>读取某条记忆的来源。</summary>
	public IReadOnlyList<MemorySource> GetSources(long memoryId) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = "SELECT id, memory_id, role, content, message_time, sequence FROM memory_sources WHERE memory_id = $id ORDER BY sequence ASC";
		AddParameter(command, "$id", memoryId);
		using SqliteDataReader reader = command.ExecuteReader();
		List<MemorySource> result = [];
		while (reader.Read())
		{
			result.Add(new MemorySource
			{
				Id = reader.GetInt64(0), MemoryId = reader.GetInt64(1), Role = reader.GetString(2),
				Content = reader.GetString(3), MessageTime = reader.IsDBNull(4) ? null : reader.GetString(4), Sequence = reader.GetInt32(5),
			});
		}
		return (IReadOnlyList<MemorySource>)result;
	});

	/// <summary>更新记忆内容与 v4 元数据。</summary>
	public bool Update(
		long id,
		string content,
		double? importance = null,
		string? tags = null,
		string? embedding = null,
		MemoryKind? kind = null,
		string? canonicalSummary = null,
		string? personaSummary = null,
		double? confidence = null,
		double? ttlDays = null,
		string? expiresAt = null,
		string? embeddingFingerprint = null)
	{
		if (importance is not null) ValidateScore(importance.Value, nameof(importance));
		if (confidence is not null) ValidateScore(confidence.Value, nameof(confidence));
		(string? Legacy, byte[]? Blob) embeddingStorage = embedding is null ? (null, null) : PrepareEmbedding(embedding);
		bool updated = _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = """
				UPDATE memories SET
					content = $content,
					importance = COALESCE($importance, importance),
					tags = COALESCE($tags, tags),
					kind = COALESCE($kind, kind),
					canonical_summary = COALESCE($canonical, canonical_summary, $content),
					persona_summary = COALESCE($persona, persona_summary, $content),
					confidence = COALESCE($confidence, confidence),
					ttl_days = COALESCE($ttl, ttl_days),
					expires_at = COALESCE($expires, expires_at),
					embedding = CASE
						WHEN $embeddingProvided = 1 THEN $embedding
						WHEN content <> $content OR COALESCE(canonical_summary, content) <> COALESCE($canonical, canonical_summary, $content) THEN NULL
						ELSE embedding
					END,
					embedding_blob = CASE
						WHEN $embeddingProvided = 1 THEN $embedding_blob
						WHEN content <> $content OR COALESCE(canonical_summary, content) <> COALESCE($canonical, canonical_summary, $content) THEN NULL
						ELSE embedding_blob
					END,
					embedding_fingerprint = CASE
						WHEN $embeddingProvided = 1 THEN $embeddingFingerprint
						WHEN content <> $content OR COALESCE(canonical_summary, content) <> COALESCE($canonical, canonical_summary, $content) THEN NULL
						ELSE embedding_fingerprint
					END,
					updated_at = $updated
				WHERE id = $id
				""";
			AddParameter(command, "$id", id);
			AddParameter(command, "$content", content);
			AddParameter(command, "$importance", importance);
			AddParameter(command, "$tags", tags);
			AddParameter(command, "$kind", kind?.ToStorage());
			AddParameter(command, "$canonical", canonicalSummary);
			AddParameter(command, "$persona", personaSummary);
			AddParameter(command, "$confidence", confidence);
			AddParameter(command, "$ttl", ttlDays);
			AddParameter(command, "$expires", expiresAt);
			AddParameter(command, "$embedding", embeddingStorage.Legacy);
			AddParameter(command, "$embedding_blob", embeddingStorage.Blob);
			AddParameter(command, "$embeddingProvided", embedding is null ? 0 : 1);
			AddParameter(command, "$embeddingFingerprint", embeddingFingerprint);
			AddParameter(command, "$updated", now);
			int count = command.ExecuteNonQuery();
			if (count > 0) RefreshMemoryIndex(connection, transaction, id);
			transaction.Commit();
			return count > 0;
		});
		return updated;
	}

	/// <summary>更新记忆状态，状态改变同步 FTS。</summary>
	public bool SetStatus(long id, MemoryStatus status, long? supersededBy = null)
	{
		bool updated = _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memories SET status = $status, superseded_by = $superseded WHERE id = $id";
			AddParameter(command, "$id", id);
			AddParameter(command, "$status", status.ToStorage());
			AddParameter(command, "$superseded", supersededBy);
			int count = command.ExecuteNonQuery();
			if (count > 0)
			{
				List<long> atomIds = [];
				using (SqliteCommand atomIdsCommand = connection.CreateCommand())
				{
					atomIdsCommand.Transaction = transaction;
					atomIdsCommand.CommandText = "SELECT id FROM memory_atoms WHERE parent_memory_id = $id AND status <> 'superseded' ORDER BY id";
					AddParameter(atomIdsCommand, "$id", id);
					using SqliteDataReader reader = atomIdsCommand.ExecuteReader();
					while (reader.Read()) atomIds.Add(reader.GetInt64(0));
				}

				using SqliteCommand atoms = connection.CreateCommand();
				atoms.Transaction = transaction;
				atoms.CommandText = "UPDATE memory_atoms SET status = $status WHERE parent_memory_id = $id AND status <> 'superseded'";
				AddParameter(atoms, "$id", id);
				AddParameter(atoms, "$status", status.ToStorage());
				atoms.ExecuteNonQuery();
				RefreshMemoryIndex(connection, transaction, id);
				foreach (long atomId in atomIds) RefreshAtomIndex(connection, transaction, atomId);
			}
			transaction.Commit();
			return count > 0;
		});
		return updated;
	}

	/// <summary>更新单个 Atom 状态并同步 Atom FTS。</summary>
	public bool SetAtomStatus(long atomId, MemoryStatus status, long? supersededBy = null)
	{
		return _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memory_atoms SET status = $status, superseded_by = $superseded WHERE id = $id";
			AddParameter(command, "$id", atomId);
			AddParameter(command, "$status", status.ToStorage());
			AddParameter(command, "$superseded", supersededBy);
			bool changed = command.ExecuteNonQuery() > 0;
			if (changed) RefreshAtomIndex(connection, transaction, atomId);
			transaction.Commit();
			return changed;
		});
	}

	/// <summary>归档或恢复记忆；Superseded 不允许普通恢复。</summary>
	public bool Archive(long id) => SetStatus(id, MemoryStatus.Archived);

	public bool Restore(long id) => _database.Locked(connection =>
	{
		using SqliteTransaction transaction = connection.BeginTransaction();
		using SqliteCommand command = connection.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = "UPDATE memories SET status = 'active', expires_at = NULL, last_accessed_at = $now WHERE id = $id AND status IN ('archived', 'expired')";
		AddParameter(command, "$id", id);
		AddParameter(command, "$now", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
		int count = command.ExecuteNonQuery();
		if (count > 0)
		{
			using SqliteCommand atoms = connection.CreateCommand();
			atoms.Transaction = transaction;
			atoms.CommandText = "UPDATE memory_atoms SET status = 'active' WHERE parent_memory_id = $id AND status IN ('archived', 'expired')";
			AddParameter(atoms, "$id", id);
			atoms.ExecuteNonQuery();
			RefreshMemoryIndex(connection, transaction, id);
			RebuildAtomIndex(connection, transaction);
		}
		transaction.Commit();
		return count > 0;
	});

	/// <summary>硬删除仅由明确的管理界面调用；外键自动清理 Atom/Source。</summary>
	public bool Delete(long id)
	{
		bool deleted = _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			if (_ftsAvailable)
			{
				using SqliteCommand atomDelete = connection.CreateCommand();
				atomDelete.Transaction = transaction;
				atomDelete.CommandText = "DELETE FROM memory_atoms_fts WHERE memory_id IN (SELECT id FROM memory_atoms WHERE parent_memory_id = $id)";
				AddParameter(atomDelete, "$id", id);
				atomDelete.ExecuteNonQuery();
			}
			command.CommandText = "DELETE FROM memories WHERE id = $id";
			AddParameter(command, "$id", id);
			bool result = command.ExecuteNonQuery() > 0;
			if (_ftsAvailable)
			{
				DeleteFtsRow(connection, transaction, "memories_fts", id);
			}
			transaction.Commit();
			return result;
		});
		return deleted;
	}

	/// <summary>清空个人记忆，不触碰 Knowledge 表。</summary>
	public void Clear()
	{
		_database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "DELETE FROM memories";
			command.ExecuteNonQuery();
			if (_ftsAvailable)
			{
				command.CommandText = "DELETE FROM memories_fts; DELETE FROM memory_atoms_fts;";
				command.ExecuteNonQuery();
			}
			transaction.Commit();
		});
	}

	/// <summary>只强化最终注入 Prompt 的记忆。</summary>
	public void MarkAccessed(IEnumerable<long> ids)
	{
		long[] unique = ids.Distinct().ToArray();
		if (unique.Length == 0) return;
		_database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memories SET access_count = access_count + 1, last_accessed_at = $now, status = CASE WHEN status = 'dormant' THEN 'active' ELSE status END WHERE id = $id";
			SqliteParameter idParameter = command.Parameters.Add("$id", SqliteType.Integer);
			SqliteParameter nowParameter = command.Parameters.Add("$now", SqliteType.Text);
			nowParameter.Value = now;
			using SqliteCommand atoms = connection.CreateCommand();
			atoms.Transaction = transaction;
			atoms.CommandText = "UPDATE memory_atoms SET status = 'active', last_accessed_at = $now WHERE parent_memory_id = $id AND status = 'dormant'";
			SqliteParameter atomIdParameter = atoms.Parameters.Add("$id", SqliteType.Integer);
			SqliteParameter atomNowParameter = atoms.Parameters.Add("$now", SqliteType.Text);
			atomNowParameter.Value = now;
			foreach (long id in unique)
			{
				idParameter.Value = id;
				command.ExecuteNonQuery();
				atomIdParameter.Value = id;
				atoms.ExecuteNonQuery();
			}
			transaction.Commit();
		});
	}

	/// <summary>强化一条重复记忆。</summary>
	public bool Reinforce(long id, double importanceIncrement = 0.02)
	{
		return _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memories SET reinforcement_count = reinforcement_count + 1, importance = MIN(1.0, importance + $increment), last_reinforced_at = $now, status = 'active' WHERE id = $id AND status <> 'superseded'";
			AddParameter(command, "$id", id);
			AddParameter(command, "$increment", Math.Max(0, importanceIncrement));
			AddParameter(command, "$now", now);
			bool updated = command.ExecuteNonQuery() > 0;
			if (updated)
			{
				using SqliteCommand atoms = connection.CreateCommand();
				atoms.Transaction = transaction;
				atoms.CommandText = "UPDATE memory_atoms SET status = CASE WHEN status = 'dormant' THEN 'active' ELSE status END, last_reinforced_at = $now WHERE parent_memory_id = $id AND status <> 'superseded'";
				AddParameter(atoms, "$id", id);
				AddParameter(atoms, "$now", now);
				atoms.ExecuteNonQuery();
			}
			transaction.Commit();
			return updated;
		});
	}

	/// <summary>读取后台引擎状态值。</summary>
	public string? GetEngineState(string key) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = "SELECT value FROM memory_engine_state WHERE key = $key";
		AddParameter(command, "$key", key);
		return command.ExecuteScalar() as string;
	});

	/// <summary>写入后台引擎状态值。</summary>
	public void SetEngineState(string key, string value) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = "INSERT INTO memory_engine_state(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
		AddParameter(command, "$key", key);
		AddParameter(command, "$value", value);
		command.ExecuteNonQuery();
	});

	/// <summary>统计个人记忆。</summary>
	public (int Active, int Atoms, int Archived, int Total) GetOverview()
	{
		return _database.Locked(connection =>
		{
			using SqliteCommand command = connection.CreateCommand();
			command.CommandText = "SELECT (SELECT COUNT(*) FROM memories WHERE status = 'active'), (SELECT COUNT(*) FROM memory_atoms WHERE status IN ('active', 'dormant')), (SELECT COUNT(*) FROM memories WHERE status = 'archived'), (SELECT COUNT(*) FROM memories)";
			using SqliteDataReader reader = command.ExecuteReader();
			return reader.Read() ? (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)) : (0, 0, 0, 0);
		});
	}

	/// <summary>计算两个向量的余弦相似度。</summary>
	public static double CosineSimilarity(float[] a, float[] b) => CosineSimilarity(a.AsSpan(), b.AsSpan());

	/// <summary>RRF 融合多个独立排名。</summary>
	public static Dictionary<long, double> FuseRrf(IReadOnlyList<IReadOnlyList<RetrievalHit>> rankings, int k = 60)
	{
		Dictionary<long, double> result = [];
		int safeK = Math.Max(1, k);
		foreach (IReadOnlyList<RetrievalHit> ranking in rankings)
		{
			for (int index = 0; index < ranking.Count; index++)
			{
				long id = ranking[index].MemoryId;
				result[id] = result.GetValueOrDefault(id) + (1.0 / (safeK + index + 1));
			}
		}
		return result;
	}

	/// <summary>按编号读取迁移所需的列，计数只包含通过有效期检查的记忆。</summary>
	internal List<MemoryExportRow> ReadTransferRows(DateTimeOffset now, int maxItems) => _database.Locked(connection =>
	{
		using SqliteCommand command = connection.CreateCommand();
		command.CommandText = """
			SELECT expires_at, status, content, kind, importance, confidence, tags,
			       canonical_summary, persona_summary, created_at, updated_at, source
			FROM memories
			""" + TransferFilter + " ORDER BY id";
		using SqliteDataReader reader = command.ExecuteReader();
		List<MemoryExportRow> result = [];
		while (reader.Read())
		{
			if (!WithinTransferLifetime(reader, now)) continue;
			if (result.Count >= maxItems) throw new MemoryTransferException(MemoryTransferErrorCategory.TooManyItems);
			result.Add(new MemoryExportRow(
				Archived: reader.GetString(1).Equals("archived", StringComparison.OrdinalIgnoreCase),
				Content: reader.GetString(2),
				Kind: reader.IsDBNull(3) ? "general" : reader.GetString(3),
				Importance: reader.GetDouble(4),
				Confidence: reader.IsDBNull(5) ? 0.8 : reader.GetDouble(5),
				Tags: reader.IsDBNull(6) ? null : reader.GetString(6),
				CanonicalSummary: reader.IsDBNull(7) ? null : reader.GetString(7),
				PersonaSummary: reader.IsDBNull(8) ? null : reader.GetString(8),
				CreatedAt: reader.GetString(9),
				UpdatedAt: reader.GetString(10),
				Source: reader.GetString(11)));
		}
		return result;
	});

	/// <summary>预览只查本次载荷的冲突。提交时在写事务内再次查询。</summary>
	internal Dictionary<string, long> FindTransferConflicts(IReadOnlyList<MemoryTransferValidatedItem> items, DateTimeOffset now) =>
		_database.Locked(connection => ReadTransferDedupeTargets(connection, null, items, now));

	/// <summary>
	/// 在同一 SQLite 事务中应用经预览签发的传输条目。
	/// 父记忆、默认 Atom 和两份 FTS 索引要么一起提交，要么一起回滚；向量队列由调用方在本方法成功返回后处理。
	/// </summary>
	internal MemoryTransferStoreCommit CommitMemoryTransfer(
		IReadOnlyList<MemoryTransferValidatedItem> items,
		MemoryTransferConflictStrategy strategy,
		DateTimeOffset now)
	{
		return _database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			MemoryTransferStoreCommit result = ApplyMemoryTransfer(transaction, items, strategy, now);
			transaction.Commit();
			return result;
		});
	}

	/// <summary>在调用方持有的事务内复查冲突并写入，提交前不触发向量任务。</summary>
	internal MemoryTransferStoreCommit ApplyMemoryTransfer(
		SqliteTransaction transaction,
		IReadOnlyList<MemoryTransferValidatedItem> items,
		MemoryTransferConflictStrategy strategy,
		DateTimeOffset now)
	{
		SqliteConnection connection = _database.ConnectionFor(transaction);
		Dictionary<string, long> existing = ReadTransferDedupeTargets(connection, transaction, items, now,
			preferNewest: strategy == MemoryTransferConflictStrategy.Overwrite);
		HashSet<string> payloadHashes = new(StringComparer.Ordinal);
		List<MemoryTransferConflict> conflicts = [];
		List<MemoryEmbeddingWorkItem> embeddingWork = [];
		int added = 0;
		int updated = 0;
		int skipped = 0;
		string timestamp = now.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

		foreach (MemoryTransferValidatedItem item in items)
		{
			if (!payloadHashes.Add(item.DedupeHash))
			{
				conflicts.Add(TransferConflict(item, MemoryTransferConflictReason.DuplicateInPayload));
				skipped++;
				continue;
			}

			if (existing.TryGetValue(item.DedupeHash, out long existingId))
			{
				conflicts.Add(TransferConflict(item, MemoryTransferConflictReason.Existing));
				if (strategy == MemoryTransferConflictStrategy.Skip)
				{
					skipped++;
					continue;
				}
				if (strategy == MemoryTransferConflictStrategy.Overwrite)
				{
					OverwriteTransferAggregate(connection, transaction, existingId, item, timestamp);
					embeddingWork.Add(new MemoryEmbeddingWorkItem
					{
						Id = existingId,
						UpdatedAt = timestamp,
						Text = item.CanonicalSummary ?? item.Content,
					});
					updated++;
					continue;
				}
			}

			long id = InsertTransferAggregate(connection, transaction, item, timestamp);
			embeddingWork.Add(new MemoryEmbeddingWorkItem
			{
				Id = id,
				UpdatedAt = timestamp,
				Text = item.CanonicalSummary ?? item.Content,
			});
			added++;
		}
		return new MemoryTransferStoreCommit(added, updated, skipped, conflicts, embeddingWork);
	}

	private static Dictionary<string, long> ReadTransferDedupeTargets(
		SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyList<MemoryTransferValidatedItem> items,
		DateTimeOffset now, bool preferNewest = false)
	{
		Dictionary<string, long> result = new(StringComparer.Ordinal);
		if (items.Count == 0) return result;
		HashSet<string> remaining = items.Select(item => item.DedupeHash).ToHashSet(StringComparer.Ordinal);
		using SqliteCommand command = connection.CreateCommand();
		command.Transaction = transaction;
		// 预览只需判断是否重复，覆盖时仍优先选择最近更新的有效记录。
		command.CommandText = "SELECT expires_at, id, kind, canonical_summary, content FROM memories"
			+ TransferFilter + (preferNewest ? " ORDER BY updated_at DESC, id DESC" : "");
		using SqliteDataReader reader = command.ExecuteReader();
		while (reader.Read())
		{
			if (!WithinTransferLifetime(reader, now)) continue;
			// 与导出、预览一致，空白摘要回退到正文（含制表符和全角空格）。
			string? summary = reader.IsDBNull(3) ? null : reader.GetString(3);
			string semantic = string.IsNullOrWhiteSpace(summary) ? reader.GetString(4) : summary;
			string hash = MemoryTransferService.ComputeDedupeHash(reader.IsDBNull(2) ? null : reader.GetString(2), semantic);
			if (!remaining.Remove(hash)) continue;
			result.Add(hash, reader.GetInt64(1));
			if (remaining.Count == 0) break;
		}
		return result;
	}

	/// <summary>迁移查询第一列为过期时间。保留时区和亚秒精度，格式异常时不迁移。</summary>
	private static bool WithinTransferLifetime(SqliteDataReader reader, DateTimeOffset now)
	{
		if (reader.IsDBNull(0)) return true;
		string value = reader.GetString(0);
		return string.IsNullOrWhiteSpace(value) || (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
			DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
			out DateTimeOffset expiresAt) && expiresAt > now);
	}

	private long InsertTransferAggregate(
		SqliteConnection connection,
		SqliteTransaction transaction,
		MemoryTransferValidatedItem item,
		string timestamp)
	{
		using SqliteCommand memory = connection.CreateCommand();
		memory.Transaction = transaction;
		memory.CommandText = """
			INSERT INTO memories
				(type, content, importance, source, tags, embedding, embedding_blob, created_at, updated_at,
				 kind, canonical_summary, persona_summary, confidence, status, ttl_days, expires_at, superseded_by, embedding_fingerprint)
			VALUES ($type, $content, $importance, $source, $tags, NULL, NULL, $created_at, $updated_at,
				 $kind, $canonical_summary, $persona_summary, $confidence, 'active', NULL, NULL, NULL, NULL);
			SELECT last_insert_rowid();
			""";
		AddTransferMemoryParameters(memory, item, timestamp);
		long memoryId = Convert.ToInt64(memory.ExecuteScalar(), CultureInfo.InvariantCulture);
		long atomId = InsertTransferAtom(connection, transaction, memoryId, item, timestamp);
		RefreshMemoryIndex(connection, transaction, memoryId);
		RefreshAtomIndex(connection, transaction, atomId);
		return memoryId;
	}

	private void OverwriteTransferAggregate(
		SqliteConnection connection,
		SqliteTransaction transaction,
		long memoryId,
		MemoryTransferValidatedItem item,
		string timestamp)
	{
		using SqliteCommand memory = connection.CreateCommand();
		memory.Transaction = transaction;
		memory.CommandText = """
			UPDATE memories SET
				type = $type,
				content = $content,
				importance = $importance,
				source = $source,
				tags = $tags,
				embedding = NULL,
				embedding_blob = NULL,
				updated_at = $updated_at,
				kind = $kind,
				canonical_summary = $canonical_summary,
				persona_summary = $persona_summary,
				confidence = $confidence,
				status = 'active',
				ttl_days = NULL,
				expires_at = NULL,
				superseded_by = NULL,
				embedding_fingerprint = NULL
			WHERE id = $id;
			""";
		AddTransferMemoryParameters(memory, item, timestamp);
		AddParameter(memory, "$id", memoryId);
		if (memory.ExecuteNonQuery() != 1) throw new InvalidOperationException("记忆传输写入失败");

		long? atomId = FindDefaultAtom(connection, transaction, memoryId);
		if (atomId is null)
		{
			atomId = InsertTransferAtom(connection, transaction, memoryId, item, timestamp);
		}
		else
		{
			using SqliteCommand atom = connection.CreateCommand();
			atom.Transaction = transaction;
			atom.CommandText = """
				UPDATE memory_atoms SET
					atom_type = $kind,
					content = $content,
					importance = $importance,
					confidence = $confidence,
					status = 'active',
					ttl_days = NULL,
					expires_at = NULL,
					superseded_by = NULL
				WHERE id = $id;
				""";
			AddParameter(atom, "$id", atomId.Value);
			AddParameter(atom, "$kind", item.Kind.ToStorage());
			AddParameter(atom, "$content", item.CanonicalSummary ?? item.Content);
			AddParameter(atom, "$importance", item.Importance);
			AddParameter(atom, "$confidence", item.Confidence);
			if (atom.ExecuteNonQuery() != 1) throw new InvalidOperationException("记忆传输写入失败");
		}
		RefreshMemoryIndex(connection, transaction, memoryId);
		RefreshAtomIndex(connection, transaction, atomId.Value);
	}

	private static void AddTransferMemoryParameters(SqliteCommand command, MemoryTransferValidatedItem item, string timestamp)
	{
		AddParameter(command, "$type", item.Kind.ToStorage());
		AddParameter(command, "$content", item.Content);
		AddParameter(command, "$importance", item.Importance);
		AddParameter(command, "$source", MemoryTransferService.ImportSource);
		AddParameter(command, "$tags", item.Tags);
		AddParameter(command, "$created_at", timestamp);
		AddParameter(command, "$updated_at", timestamp);
		AddParameter(command, "$kind", item.Kind.ToStorage());
		AddParameter(command, "$canonical_summary", item.CanonicalSummary ?? item.Content);
		AddParameter(command, "$persona_summary", item.PersonaSummary ?? item.Content);
		AddParameter(command, "$confidence", item.Confidence);
	}

	private static long InsertTransferAtom(
		SqliteConnection connection,
		SqliteTransaction transaction,
		long memoryId,
		MemoryTransferValidatedItem item,
		string timestamp)
	{
		using SqliteCommand atom = connection.CreateCommand();
		atom.Transaction = transaction;
		atom.CommandText = """
			INSERT INTO memory_atoms
				(parent_memory_id, atom_type, content, importance, confidence, status, created_at)
			VALUES ($parent_memory_id, $kind, $content, $importance, $confidence, 'active', $created_at);
			SELECT last_insert_rowid();
			""";
		AddParameter(atom, "$parent_memory_id", memoryId);
		AddParameter(atom, "$kind", item.Kind.ToStorage());
		AddParameter(atom, "$content", item.CanonicalSummary ?? item.Content);
		AddParameter(atom, "$importance", item.Importance);
		AddParameter(atom, "$confidence", item.Confidence);
		AddParameter(atom, "$created_at", timestamp);
		return Convert.ToInt64(atom.ExecuteScalar(), CultureInfo.InvariantCulture);
	}

	private static long? FindDefaultAtom(SqliteConnection connection, SqliteTransaction transaction, long memoryId)
	{
		using SqliteCommand command = connection.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = "SELECT id FROM memory_atoms WHERE parent_memory_id = $parent_memory_id ORDER BY id ASC LIMIT 1";
		AddParameter(command, "$parent_memory_id", memoryId);
		object? value = command.ExecuteScalar();
		return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
	}

	private static MemoryTransferConflict TransferConflict(MemoryTransferValidatedItem item, MemoryTransferConflictReason reason) => new()
	{
		ItemIndex = item.ItemIndex,
		DedupeHash = item.DedupeHash,
		Kind = item.Kind.ToStorage(),
		Reason = reason,
	};

	private const string BaseSelect = "SELECT id, type, content, importance, source, tags, embedding, embedding_blob, created_at, updated_at, kind, canonical_summary, persona_summary, confidence, status, access_count, reinforcement_count, last_accessed_at, last_reinforced_at, ttl_days, expires_at, superseded_by, embedding_fingerprint FROM memories";
	private const string SelectAllSql = BaseSelect + " ORDER BY importance DESC, id DESC LIMIT $limit";
	private const string SelectByIdSql = BaseSelect + " WHERE id = $id";
	private const string TransferFilter = " WHERE superseded_by IS NULL AND status COLLATE NOCASE IN ('active', 'dormant', 'archived')";
	private const string SelectUnembeddedSql = BaseSelect + """
		 WHERE id > $afterId
		   AND status IN ('active', 'dormant')
		   AND (
			   (embedding_blob IS NULL AND (embedding IS NULL OR embedding = ''))
			   OR ($fingerprint IS NOT NULL AND (embedding_fingerprint IS NULL OR embedding_fingerprint <> $fingerprint))
			 )
		 ORDER BY id ASC LIMIT $limit
		""";
	private const string AtomColumns = "id, parent_memory_id, atom_type, content, importance, confidence, status, created_at, last_accessed_at, last_reinforced_at, ttl_days, expires_at, reinforcement_count, decay_type, entities, superseded_by";
	private const string AtomSelect = "SELECT " + AtomColumns + " FROM memory_atoms";
	private const string SelectAtomsSql = AtomSelect + " ORDER BY importance DESC, id DESC LIMIT $limit OFFSET $offset";
	private const string SelectAtomsByParentSql = AtomSelect + " WHERE parent_memory_id = $parent ORDER BY importance DESC, id DESC LIMIT $limit OFFSET $offset";
	private const string SelectAtomsByStatusSql = AtomSelect + " WHERE status = $status ORDER BY importance DESC, id DESC LIMIT $limit OFFSET $offset";
	private const string SelectAtomsByParentAndStatusSql = AtomSelect + " WHERE parent_memory_id = $parent AND status = $status ORDER BY importance DESC, id DESC LIMIT $limit OFFSET $offset";

	private static List<MemoryItem> ReadItems(SqliteCommand command)
	{
		using SqliteDataReader reader = command.ExecuteReader();
		List<MemoryItem> result = [];
		while (reader.Read()) result.Add(ReadRow(reader));
		return result;
	}

	private static MemoryItem ReadRow(SqliteDataReader reader)
	{
		string? legacy = reader.IsDBNull(6) ? null : reader.GetString(6);
		byte[]? blob = reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7);
		string? compatibilityEmbedding = legacy;
		if (compatibilityEmbedding is null && blob is not null && EmbeddingVectorCodec.TryDecode(blob, out float[] vector))
		{
			compatibilityEmbedding = EmbeddingVectorCodec.ToJson(vector);
		}
		return new MemoryItem
		{
			Id = reader.GetInt64(0),
			Type = reader.GetString(1),
			Content = reader.GetString(2),
			Importance = reader.GetDouble(3),
			Source = reader.GetString(4),
			Tags = reader.IsDBNull(5) ? null : reader.GetString(5),
			Embedding = compatibilityEmbedding,
			EmbeddingBlob = blob,
			CreatedAt = reader.GetString(8),
			UpdatedAt = reader.GetString(9),
			Kind = reader.IsDBNull(10) ? "general" : reader.GetString(10),
			CanonicalSummary = reader.IsDBNull(11) ? null : reader.GetString(11),
			PersonaSummary = reader.IsDBNull(12) ? null : reader.GetString(12),
			Confidence = reader.IsDBNull(13) ? 0.8 : reader.GetDouble(13),
			Status = reader.IsDBNull(14) ? "active" : reader.GetString(14),
			AccessCount = reader.IsDBNull(15) ? 0 : reader.GetInt32(15),
			ReinforcementCount = reader.IsDBNull(16) ? 0 : reader.GetInt32(16),
			LastAccessedAt = reader.IsDBNull(17) ? null : reader.GetString(17),
			LastReinforcedAt = reader.IsDBNull(18) ? null : reader.GetString(18),
			TtlDays = reader.IsDBNull(19) ? null : reader.GetDouble(19),
			ExpiresAt = reader.IsDBNull(20) ? null : reader.GetString(20),
			SupersededBy = reader.IsDBNull(21) ? null : reader.GetInt64(21),
			EmbeddingFingerprint = reader.IsDBNull(22) ? null : reader.GetString(22),
		};
	}

	private static MemoryAtom ReadAtom(SqliteDataReader reader) => new()
	{
		Id = reader.GetInt64(0), ParentMemoryId = reader.GetInt64(1), AtomType = reader.GetString(2), Content = reader.GetString(3),
		Importance = reader.GetDouble(4), Confidence = reader.GetDouble(5), Status = MemoryStatusExtensions.Parse(reader.GetString(6)), CreatedAt = reader.GetString(7),
		LastAccessedAt = reader.IsDBNull(8) ? null : reader.GetString(8), LastReinforcedAt = reader.IsDBNull(9) ? null : reader.GetString(9),
		TtlDays = reader.IsDBNull(10) ? null : reader.GetDouble(10), ExpiresAt = reader.IsDBNull(11) ? null : reader.GetString(11),
		ReinforcementCount = reader.GetInt32(12), DecayType = reader.GetString(13), Entities = reader.IsDBNull(14) ? null : reader.GetString(14),
		SupersededBy = reader.IsDBNull(15) ? null : reader.GetInt64(15),
	};

	private void MigrateLegacyEmbeddings(IReadOnlyList<(long Id, byte[] Blob)> migrations)
	{
		_database.Locked(connection =>
		{
			using SqliteTransaction transaction = connection.BeginTransaction();
			using SqliteCommand command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = "UPDATE memories SET embedding = NULL, embedding_blob = $embedding_blob WHERE id = $id AND embedding IS NOT NULL";
			SqliteParameter idParameter = command.Parameters.Add("$id", SqliteType.Integer);
			SqliteParameter embeddingParameter = command.Parameters.Add("$embedding_blob", SqliteType.Blob);
			foreach ((long id, byte[] blob) in migrations)
			{
				idParameter.Value = id;
				embeddingParameter.Value = blob;
				command.ExecuteNonQuery();
			}
			transaction.Commit();
		});
	}

	internal Dictionary<long, MemoryItem> GetMany(IReadOnlyList<RetrievalHit> hits)
	{
		if (hits.Count == 0) return [];
		return _database.Locked(connection =>
		{
			Dictionary<long, MemoryItem> result = new(hits.Count);
			foreach (RetrievalHit[] batch in hits.Chunk(MaxBatchIds))
			{
				string parameters = string.Join(", ", batch.Select((_, index) => $"$id{index}"));
				using SqliteCommand command = connection.CreateCommand();
				command.CommandText = $"{BaseSelect} WHERE id IN ({parameters})"; // nosemgrep
				for (int index = 0; index < batch.Length; index++)
					AddParameter(command, $"$id{index}", batch[index].MemoryId);
				using SqliteDataReader reader = command.ExecuteReader();
				while (reader.Read())
				{
					MemoryItem item = ReadRow(reader);
					result[item.Id] = item;
				}
			}
			return result;
		});
	}

	private static (string? Legacy, byte[]? Blob) PrepareEmbedding(string? embedding)
	{
		if (string.IsNullOrWhiteSpace(embedding)) return (null, null);
		return EmbeddingVectorCodec.TryDecodeJson(embedding, out float[] vector)
			? (null, EmbeddingVectorCodec.Encode(vector))
			: (embedding, null);
	}

	private static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
	{
		if (a.Length != b.Length || a.Length == 0) return 0;
		float similarity = TensorPrimitives.CosineSimilarity(a, b);
		return float.IsFinite(similarity) ? similarity : 0;
	}

	private static void ValidateScore(double value, string name)
	{
		if (!double.IsFinite(value) || value is < 0 or > 1) throw new ArgumentOutOfRangeException(name, "分数必须在 0 到 1 之间");
	}

	private static bool IsFiniteVector(ReadOnlySpan<float> vector)
	{
		foreach (float value in vector)
			if (!float.IsFinite(value)) return false;
		return true;
	}

	private static void AddParameter(SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

	private static (List<RetrievalHit> Hits, List<RetrievalHit> ParentHits) ReadHits(SqliteCommand command, bool atoms)
	{
		using SqliteDataReader reader = command.ExecuteReader();
		List<RetrievalHit> hits = [];
		List<RetrievalHit> parents = [];
		while (reader.Read())
		{
			int rank = hits.Count + 1;
			hits.Add(new RetrievalHit(reader.GetInt64(0), 1.0 / rank, rank));
			if (atoms) parents.Add(new RetrievalHit(reader.GetInt64(1), 1.0 / rank, rank));
		}
		return (hits, parents);
	}

	private void InitializeFts()
	{
		_database.Locked(connection =>
		{
			try
			{
				CreateFts(connection, "trigram");
			}
			catch (SqliteException)
			{
				try
				{
					CreateFts(connection, "unicode61");
				}
				catch (SqliteException)
				{
					_ftsAvailable = false;
					return;
				}
			}
			_ftsAvailable = true;
			using SqliteCommand rebuild = connection.CreateCommand();
			rebuild.CommandText = """
				DELETE FROM memories_fts;
				INSERT INTO memories_fts(memory_id, content, tags)
				SELECT id, COALESCE(content, '') || ' ' || COALESCE(canonical_summary, '') || ' ' || COALESCE(persona_summary, ''), COALESCE(tags, '')
				FROM memories WHERE status IN ('active', 'dormant');
				DELETE FROM memory_atoms_fts;
				INSERT INTO memory_atoms_fts(memory_id, content)
				SELECT id, content FROM memory_atoms WHERE status IN ('active', 'dormant');
				""";
			try { rebuild.ExecuteNonQuery(); }
			catch (SqliteException) { _ftsAvailable = false; }
		});
	}

	private static void CreateFts(SqliteConnection connection, string tokenizer)
	{
		using SqliteCommand command = connection.CreateCommand();
		// tokenizer 只允许 SQLite 支持的两个固定字面量。
		command.CommandText = tokenizer switch // nosemgrep
		{
			"trigram" => """
				CREATE VIRTUAL TABLE IF NOT EXISTS memories_fts USING fts5(memory_id UNINDEXED, content, tags, tokenize = 'trigram');
				CREATE VIRTUAL TABLE IF NOT EXISTS memory_atoms_fts USING fts5(memory_id UNINDEXED, content, tokenize = 'trigram');
				""",
			"unicode61" => """
				CREATE VIRTUAL TABLE IF NOT EXISTS memories_fts USING fts5(memory_id UNINDEXED, content, tags, tokenize = 'unicode61');
				CREATE VIRTUAL TABLE IF NOT EXISTS memory_atoms_fts USING fts5(memory_id UNINDEXED, content, tokenize = 'unicode61');
				""",
			_ => throw new ArgumentOutOfRangeException(nameof(tokenizer)),
		};
		command.ExecuteNonQuery();
	}

	private void RefreshMemoryIndex(SqliteConnection connection, SqliteTransaction transaction, long id)
	{
		if (!_ftsAvailable) return;
		DeleteFtsRow(connection, transaction, "memories_fts", id);
		using SqliteCommand insert = connection.CreateCommand();
		insert.Transaction = transaction;
		insert.CommandText = """
			INSERT INTO memories_fts(memory_id, content, tags)
			SELECT id, COALESCE(content, '') || ' ' || COALESCE(canonical_summary, '') || ' ' || COALESCE(persona_summary, ''), COALESCE(tags, '')
			FROM memories WHERE id = $id AND status IN ('active', 'dormant')
			""";
		AddParameter(insert, "$id", id);
		insert.ExecuteNonQuery();
	}

	private void RefreshAtomIndex(SqliteConnection connection, SqliteTransaction transaction, long id)
	{
		if (!_ftsAvailable) return;
		DeleteFtsRow(connection, transaction, "memory_atoms_fts", id);
		using SqliteCommand insert = connection.CreateCommand();
		insert.Transaction = transaction;
		insert.CommandText = "INSERT INTO memory_atoms_fts(memory_id, content) SELECT id, content FROM memory_atoms WHERE id = $id AND status IN ('active', 'dormant')";
		AddParameter(insert, "$id", id);
		insert.ExecuteNonQuery();
	}

	private void RebuildAtomIndex(SqliteConnection connection, SqliteTransaction transaction)
	{
		if (!_ftsAvailable) return;
		using SqliteCommand command = connection.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = "DELETE FROM memory_atoms_fts; INSERT INTO memory_atoms_fts(memory_id, content) SELECT id, content FROM memory_atoms WHERE status IN ('active', 'dormant');";
		command.ExecuteNonQuery();
	}

	private static void DeleteFtsRow(SqliteConnection connection, SqliteTransaction transaction, string table, long id)
	{
		using SqliteCommand command = connection.CreateCommand();
		command.Transaction = transaction;
		// FTS 表只允许内部固定表名。
		command.CommandText = table switch // nosemgrep
		{
			"memories_fts" => "DELETE FROM memories_fts WHERE memory_id = $id",
			"memory_atoms_fts" => "DELETE FROM memory_atoms_fts WHERE memory_id = $id",
			_ => throw new ArgumentOutOfRangeException(nameof(table)),
		};
		AddParameter(command, "$id", id);
		command.ExecuteNonQuery();
	}
}
