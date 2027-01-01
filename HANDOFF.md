# Nori Desktop 安全与性能优化交接

## 1. 当前总目标与验收标准

完成云存档与记忆迁移的客户端安全和性能优化，验收要求是打包不访问无关密钥、超限或残缺的存档在写入前被拒绝、恢复失败整批回滚、重试保持去重与合并语义、相关测试通过且同一批合成数据的耗时与分配量下降。

本专项已通过本地验收。恢复事务、实际响应读取量、异常文档、去重和会话切换均已复核。最终全量测试覆盖上一阶段最后加入的两个用例。未延续日志、ZIP 或依赖工作。

## 2. 已完成改动清单

本次提交基于 `main` 分支的 `72d9d85`。以下路径相对仓库根目录。

| 文件 | 关键改动 |
| --- | --- |
| `app/desktop/Nori.Core/Cloud/AccountSession.cs` | `Current` 单次查询登录字段，`Save` 和 `Clear` 批量提交。`IfCurrent` 与 `ClearIfCurrent` 保护本机操作，避免旧响应更新新会话。 |
| `app/desktop/Nori.Core.Tests/AccountSessionTests.cs` | 用临时触发器验证保存和清除会话中断时整批回滚。 |
| `app/desktop/Nori.Desktop/Account/SignInCoordinator.cs` | `SubmitAsync` 在询问前拒绝残缺条款清单。`SignOutAsync` 只清理原会话。 |
| `app/desktop/Nori.Desktop.Tests/SignInCoordinatorTests.cs` | 覆盖缺失、残缺清单和注销期间同一账户重新登录。 |
| `app/desktop/Nori.Core/Configuration/ConfigStore.cs` | `GetWhere` 在读取配置值、解析和迁移前按键名筛选。`SetBatch` 内部重载允许在同一事务中执行关联写入。 |
| `app/desktop/Nori.Core/Data/NoriDatabase.cs` | `ConnectionFor` 校验事务归属，拒绝跨连接写入。 |
| `app/desktop/Nori.Core/Proactive/ReminderStore.cs` | `AddExact` 支持调用方事务，只忽略同编号冲突。 |
| `app/desktop/Nori.Core/Cloud/CloudSaveService.cs` | `Build` 按白名单与敏感后缀筛选，返回已计量 JSON。`Parse` 检查 UTF-8 字节数与重复字段。`Restore` 检查嵌套列表、版本、非有限分数和提醒日期，统一提交记忆、提醒、偏好与本机版本，提交后排队。 |
| `app/desktop/Nori.Core/Cloud/CloudSyncService.cs` | `BackupAsync` 上传已计量的 JSON。`ApplyRestore` 用 `RevisionValue` 生成与下载账户绑定的版本记录，随内容提交。状态、备份、恢复和删除均核对发起请求的会话。 |
| `app/desktop/Nori.Core/Cloud/NoriCloudClient.cs` | `SendAsync` 只等响应头，`SendJsonAsync` 在同一超时预算内按实际字节限流解析。`ParseSaveSnapshot` 检查结构、文档大小和版本，状态不返回正文。`ParseUpload` 和 `ParseDelete` 校验回执。`ReadLegal` 拒绝残缺条款。 |
| `app/desktop/Nori.Core/Memory/MemoryStore.cs` | `ReadTransferRows` 只取迁移所需列。`WithinTransferLifetime` 统一有效期检查。`FindTransferConflicts` 和 `ReadTransferDedupeTargets` 仅保留本批匹配项。`ApplyMemoryTransfer` 在本地导入或云恢复的事务内复查冲突，覆盖时优先最新记录。 |
| `app/desktop/Nori.Core/Memory/MemoryTransferModels.cs` | `MemoryExportRow` 不含向量和访问历史。嵌套文档反序列化要求列表存在，并拒绝未知记忆字段。 |
| `app/desktop/Nori.Core/Memory/MemoryTransferService.cs` | `ExportResult` 和 `PreviewDocument` 使用专用查询。`PendingPreview` 记录原始 UTF-8 字节数，`Revalidate` 复核字段、分数和摘要。`ApplyPreview` 复用令牌消费与校验，`QueueEmbeddings` 在提交后执行。 |
| `app/desktop/Nori.Core.Tests/CloudSaveServiceTests.cs` | 验证密钥库零访问、计量与上传内容一致、UTF-8 临界值、嵌套集合为 null、无偏好的恢复失败和跨库误接。 |
| `app/desktop/Nori.Core.Tests/CloudSyncServiceTests.cs` | 覆盖超限与无效版本、异常嵌套字段、删除回执、切换账户、写入和提交故障、回滚、重试及向量任务时序。 |
| `app/desktop/Nori.Core.Tests/NoriCloudClientTests.cs` | 计数流验证实际读取量，覆盖 3 MiB 和 4 MiB 边界、超时、只读元信息、无效响应与注销。 |
| `app/desktop/Nori.Core.Tests/MemoryTransferTests.cs` | 覆盖有效记录计数、导出顺序、提交前新增重复项、空白摘要、UTF-8 临界值预览与提交、无效编码和事务回滚后拒绝令牌重放。 |
| `docs/云存档与记忆迁移审计.md` | 新增审计记录，含本地测量方法、性能对照、验证范围与限制。 |
| `HANDOFF.md` | 本次交接记录。 |

## 3. 已运行验证与真实结果

以下命令从 `app/desktop` 执行，两个测试项目均已恢复依赖。

```bash
rtk dotnet restore Nori.Core.Tests/Nori.Core.Tests.csproj
rtk dotnet restore Nori.Desktop.Tests/Nori.Desktop.Tests.csproj
rtk dotnet test Nori.Core.Tests/Nori.Core.Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~Cloud|FullyQualifiedName~Memory|FullyQualifiedName~ConfigStore|FullyQualifiedName~ConfigValue|FullyQualifiedName~ReminderStore|FullyQualifiedName~EmbeddingVector|FullyQualifiedName~AccountSession|FullyQualifiedName~迁移原子幂等并生成有界备份'
rtk dotnet test Nori.Desktop.Tests/Nori.Desktop.Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~BridgeCommandsTests.NativeMemory|FullyQualifiedName~BridgeCommandsTests.memory_transfer|FullyQualifiedName~BridgeCommandsTests.安全模式|FullyQualifiedName~BridgeCommandsTests.记忆'
rtk git diff --check
```

- 续接后最终核心测试 282 项通过，桌面测试 23 项通过，共 305 项，均无警告。`git diff --check` 通过。桌面筛选已改用实际类和方法名。
- 续接时在临时库复现 4 例 `SqliteException` 后部分数据保留，详见审计报告。修复后 6 个同步故障用例均通过。模拟最终提交失败时须在已有版本记录上使用 `AFTER UPDATE`，原先的 `AFTER INSERT` 未触发，导致 `Expected: False Actual: True`，已修正。
- 修复前的两项失败摘要为 `Expected: 0 Actual: 2`（密钥库访问次数）和 `System.NullReferenceException : Object reference not set to an instance of an object.`（恢复嵌套记忆列表为 null 的存档）。两项均已通过回归验证。
- Linux x64、.NET 10.0.16、Release，500 条合成记忆，每条带 1,536 维向量。预热 3 次后取 9 次中位数。导出从 167.56 ms 降到 7.33 ms，单次线程分配从 22,843,680 降到 1,201,464 字节。打包从 160.02 ms 降到 10.09 ms，匹配末条的预览与跳过从 307.98 ms 降到 7.01 ms。临时基准程序和数据已清理。
- 使用临时 SQLite 库与模拟 HTTP 响应，未连接真实云服务，未验证服务端、Windows、macOS 或全量 CI。上面的性能数据来自上一阶段，未测量恢复事务耗时。
- 续接后再次运行核心筛选测试 282 项、桌面桥接筛选测试 23 项，均通过且无警告。`dotnet build Nori.slnx --configuration Release --no-restore` 通过 13 个项目，0 错误、0 警告。`pnpm install --frozen-lockfile --ignore-scripts`、`pnpm theme:check`、`pnpm build`、`pnpm test`（26 项）和 `pnpm lint` 均通过。`git diff --check` 通过。
- 上一阶段全量 .NET 测试通过 2,653 项，之后又为普通 JSON 解析和提醒日期增加检查与回归测试。当时的 `dotnet list Nori.slnx package --vulnerable --include-transitive` 未报告已知漏洞。

### 最新复核结果

- 单独运行上轮最后加入的两项测试均通过。进一步使用计数流发现部分路径在检查前已读完 3,149,824 字节。首组边界检查修正前 21 项失败、修正后 23 项全部通过。第二组复现了无效 Unicode、未确认删除和恰好达到字节上限时提交失败等问题，修正前 5 项失败、修正后 18 项全部通过。
- 请求中切换账户的 4 个用例修正前全部失败，旧响应会清掉新登录或改写版本号。修正后账户和同步筛选 65 项通过。补充桌面注销、条款以及固定时钟测试后重新构建并运行全量测试。
- `rtk dotnet build Nori.slnx --configuration Release --no-restore` 通过 13 个项目，0 错误、0 警告。`rtk dotnet test Nori.slnx --configuration Release --no-build --no-restore -m:1` 通过 4 个测试项目共 2,692 项，0 警告。`rtk git diff --check` 通过。
- 最终 Release 程序集独立复测 500 条带向量的合成记忆。导出、打包、预览并跳过首条与末条的中位耗时分别为 7.69、9.78、0.14 和 7.09 ms。样本重新生成，分配量和测量限制见审计报告。临时程序及数据库已清理。

## 4. 未完成事项与下一步第一条指令

本地验收无未解决失败。若下一步安排服务联调，先在授权测试环境核对删除成功回执、错误响应和元信息大小，再验证客户端的上传、冲突、恢复与删除。第 2 节列出的改动随本次提交一并保存。前端与依赖扫描沿用上阶段记录。

## 5. 关键约束与已排雷结论

- `app/desktop/Nori.Core/Nori.Core.csproj` 与 `app/desktop/pnpm-lock.yaml` 的依赖改动在本轮开始前已存在。保留这些改动，不将其混入本轮提交。
- 存档文档上限沿用 4 MiB。本轮为完整响应另预留 64 KiB，元信息请求整份响应限 64 KiB。这是客户端选择，尚未在真实服务验证。不能只依赖响应头或服务端自报字节数。
- 普通 JSON 响应限 3 MiB。保留 `ResponseHeadersRead` 和覆盖正文的超时。删除需要 `ok: true` 或 `removed: true`。宿主登录、注销与同步共用同一个 `AccountSession`。忽略迟到响应只保护本机状态，无法撤销服务端已执行的操作。
- 保留安全模式网络限制、云存档白名单、动态敏感后缀过滤、预览令牌一次性消费及事务内冲突复查。仅用合成测试数据，不记录真实路径、凭据或用户正文。
- 恢复依赖同一数据库连接。提交后再排队向量任务，回滚后需要重新预览。直接恢复不修改同步版本。查不到匹配项时去重仍需扫描有效候选，覆盖最新记录时仍需排序。
- 迁移路径不要恢复全量 `GetAll(int.MaxValue)`，它会装载向量并为兼容字段生成 JSON。计量数据仅反映上述本地样本，线程分配量不能代表峰值内存。
