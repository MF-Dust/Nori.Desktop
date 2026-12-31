using Nori.Core.FirstRun;

namespace Nori.Core.Tests;

/// <summary>
/// 首次运行向导的状态机与 AI 草稿。
///
/// 这一族对着 Vue 版 <c>wizard.ts</c> / <c>aiDraft.ts</c> 的行为写 —— 迁移成原生时
/// 最容易丢的就是这些没有画面的规则：末步不能再前进、提交失败要停在末步可重试、
/// 只选了协议不该触发一次保存。
/// </summary>
public sealed class FirstRunWizardTests
{
	private static FirstRunWizard Ok() => new(_ => Task.CompletedTask);

	private static FirstRunWizard Fails(string message) =>
		new(_ => Task.FromException(new InvalidOperationException(message)));

	[Fact]
	public void 起点是欢迎页且不能后退()
	{
		WizardState state = Ok().Snapshot();

		Assert.Equal(0, state.Index);
		Assert.Equal(WizardStep.Welcome, state.Step);
		Assert.True(state.IsFirst);
		Assert.False(state.IsLast);
		Assert.True(state.CanNext);
		Assert.False(state.CanPrev);
	}

	/// <summary>
	/// 前四步与 Vue 版一致；使用方法一步插在完成页之前：用户反馈装好后不知道怎么用，
	/// 要在点「开始使用」之前把入口讲清楚。
	/// </summary>
	[Fact]
	public void 六步顺序中使用方法紧挨完成页()
	{
		Assert.Equal(
			[WizardStep.Welcome, WizardStep.Language, WizardStep.Model, WizardStep.Ai, WizardStep.Guide, WizardStep.Ready],
			FirstRunWizard.Order);
	}

	/// <summary>使用方法一步只是说明，没有门：一路前进就能走到完成页。</summary>
	[Fact]
	public void 使用方法一步不挡前进()
	{
		FirstRunWizard wizard = Ok();
		while (wizard.Snapshot().Step != WizardStep.Guide) Assert.True(wizard.Next());

		Assert.True(wizard.Snapshot().CanNext);
		Assert.True(wizard.Next());
		Assert.Equal(WizardStep.Ready, wizard.Snapshot().Step);
		Assert.True(wizard.Snapshot().IsLast);
	}

	[Fact]
	public void 走到末步就不能再前进()
	{
		FirstRunWizard wizard = Ok();
		for (int step = 0; step < FirstRunWizard.Order.Count - 1; step++) Assert.True(wizard.Next());

		WizardState state = wizard.Snapshot();
		Assert.True(state.IsLast);
		Assert.False(state.CanNext);
		Assert.False(wizard.Next());
	}

	/// <summary>方向给转场动画用：前进和后退的动画不一样。</summary>
	[Fact]
	public void 方向跟着前进后退走()
	{
		FirstRunWizard wizard = Ok();
		wizard.Next();
		Assert.Equal(1, wizard.Snapshot().Direction);
		wizard.Prev();
		Assert.Equal(-1, wizard.Snapshot().Direction);
	}

	// ── 阻断 ───────────────────────────────────────────────────────────────

	/// <summary>模型那一步没选到东西就该挡住，否则用户带着空配置进主界面。</summary>
	[Fact]
	public void 阻断之后前进不了()
	{
		FirstRunWizard wizard = Ok();
		wizard.BlockStep("请先导入一个形象");

		WizardState blocked = wizard.Snapshot();
		Assert.False(blocked.CanNext);
		Assert.Equal("请先导入一个形象", blocked.StepError);
		Assert.False(wizard.Next());

		wizard.ClearStep();
		Assert.True(wizard.Snapshot().CanNext);
		Assert.Empty(wizard.Snapshot().StepError);
		Assert.True(wizard.Next());
	}

	/// <summary>阻断是**按步**记的：在这一步被挡，不该连累别的步骤。</summary>
	[Fact]
	public void 阻断只作用于被阻断的那一步()
	{
		FirstRunWizard wizard = Ok();
		wizard.Next();                       // language
		wizard.BlockStep("这一步出错了");
		Assert.False(wizard.Next());

		wizard.Prev();                       // 回到 welcome
		Assert.True(wizard.Snapshot().CanNext);
		Assert.Empty(wizard.Snapshot().StepError);
	}

	/// <summary>后退会清掉当前步骤的错误显示，但阻断本身还在那一步上。</summary>
	[Fact]
	public void 后退清掉错误显示()
	{
		FirstRunWizard wizard = Ok();
		wizard.Next();
		wizard.BlockStep("失败");
		wizard.Prev();

		Assert.Empty(wizard.Snapshot().StepError);
		wizard.Next();
		// 回到那一步，阻断仍然生效 —— 没有人来清过它。
		Assert.False(wizard.Snapshot().CanNext);
	}

	// ── 提交 ───────────────────────────────────────────────────────────────

	[Fact]
	public async Task 提交成功之后停在末步()
	{
		int calls = 0;
		FirstRunWizard wizard = new(_ =>
		{
			calls++;
			return Task.CompletedTask;
		});
		for (int step = 0; step < FirstRunWizard.Order.Count - 1; step++) wizard.Next();

		Assert.True(await wizard.FinishAsync());
		Assert.Equal(1, calls);

		WizardState state = wizard.Snapshot();
		Assert.True(state.IsLast);
		Assert.Equal(WizardFinishState.Idle, state.FinishState);
		Assert.Empty(state.FinishError);
	}

	/// <summary>失败要留在末步、把原因摆出来，并且允许再按一次。</summary>
	[Fact]
	public async Task 提交失败可以原地重试()
	{
		int calls = 0;
		FirstRunWizard wizard = new(_ =>
		{
			calls++;
			return calls == 1
				? Task.FromException(new InvalidOperationException("写配置失败"))
				: Task.CompletedTask;
		});
		for (int step = 0; step < FirstRunWizard.Order.Count - 1; step++) wizard.Next();

		Assert.False(await wizard.FinishAsync());

		WizardState failed = wizard.Snapshot();
		Assert.Equal(WizardFinishState.Failed, failed.FinishState);
		Assert.Equal("写配置失败", failed.FinishError);
		Assert.True(failed.IsLast);

		Assert.True(await wizard.FinishAsync());
		Assert.Equal(2, calls);
		WizardState retried = wizard.Snapshot();
		Assert.Equal(WizardFinishState.Idle, retried.FinishState);
		Assert.Empty(retried.FinishError);
		Assert.True(retried.IsLast);
	}

	/// <summary>失败之后回头改东西，就不该还挂着上一次的错误。</summary>
	[Fact]
	public async Task 提交失败后后退清掉失败态()
	{
		FirstRunWizard wizard = Fails("写配置失败");
		for (int step = 0; step < FirstRunWizard.Order.Count - 1; step++) wizard.Next();
		await wizard.FinishAsync();

		Assert.True(wizard.Prev());
		WizardState state = wizard.Snapshot();
		Assert.Equal(WizardFinishState.Idle, state.FinishState);
		Assert.Empty(state.FinishError);
	}

	/// <summary>提交途中不许后退 —— 那会把一次正在写配置的操作丢在半路。</summary>
	[Fact]
	public async Task 提交途中不能后退()
	{
		TaskCompletionSource gate = new();
		FirstRunWizard wizard = new(_ => gate.Task);
		for (int step = 0; step < FirstRunWizard.Order.Count - 1; step++) wizard.Next();

		Task<bool> submitting = wizard.FinishAsync();
		Assert.Equal(WizardFinishState.Submitting, wizard.Snapshot().FinishState);
		Assert.False(wizard.Snapshot().CanPrev);
		Assert.False(wizard.Prev());
		// 提交中再按一次不该叠一次调用。
		Assert.False(await wizard.FinishAsync());

		gate.SetResult();
		Assert.True(await submitting);
	}

	// ── AI 草稿 ────────────────────────────────────────────────────────────

	/// <summary>只选了协议不算填过：没有密钥也没有模型，保存下去没有意义。</summary>
	[Fact]
	public void 只选协议不触发保存()
	{
		Assert.Null(AiDraftDefaults.BuildPatch(new AiDraft {Provider = AiDraftDefaults.Anthropic}));
		Assert.False(AiDraftDefaults.IsFilled(new AiDraft()));
	}

	/// <summary>只有空白的那几项按没填算，不能把一串空格写进配置。</summary>
	[Theory]
	[InlineData("TEST_ONLY_API_KEY", "", "", true)]
	[InlineData("", "gpt-x", "", true)]
	[InlineData("", "", "https://example.test/v1", true)]
	[InlineData("   ", "\t", "  ", false)]
	public void 任意一项填了就要保存(string apiKey, string model, string baseUrl, bool expectedFilled)
	{
		AiDraft draft = new() {ApiKey = apiKey, Model = model, BaseUrl = baseUrl};

		Assert.Equal(expectedFilled, AiDraftDefaults.IsFilled(draft));
		if (expectedFilled) Assert.NotNull(AiDraftDefaults.BuildPatch(draft));
		else Assert.Null(AiDraftDefaults.BuildPatch(draft));
	}

	/// <summary>
	/// 补丁里**一定要带地址**。这一步验证过的就是那个地址，不写下去会出现
	/// 「向导里能拉到模型，进主界面却连不上」。
	/// </summary>
	[Fact]
	public void 没填地址时写入该协议的默认地址()
	{
		AiChatPatch patch = Assert.IsType<AiChatPatch>(
			AiDraftDefaults.BuildPatch(new AiDraft {Provider = AiDraftDefaults.Google, ApiKey = "TEST_ONLY_GOOGLE_API_KEY"}));

		Assert.Equal("https://generativelanguage.googleapis.com/v1beta", patch.BaseUrl);
		Assert.Equal(AiDraftDefaults.Google, patch.Provider);
		Assert.Equal("TEST_ONLY_GOOGLE_API_KEY", patch.ApiKey);
		Assert.Null(patch.Model);
	}

	[Fact]
	public void 填了地址就用填的()
	{
		AiChatPatch patch = Assert.IsType<AiChatPatch>(AiDraftDefaults.BuildPatch(
			new AiDraft {BaseUrl = "  https://proxy.test/v1  ", ApiKey = "TEST_ONLY_API_KEY_X"}));

		Assert.Equal("https://proxy.test/v1", patch.BaseUrl);
	}

	/// <summary>向导下拉框显示协议名而不是 openai_responses 这种内部值，叫法跟设置页保持一致。</summary>
	[Fact]
	public void 协议显示名与设置页一致且未知协议原样显示()
	{
		Assert.Equal(
			["OpenAI Chat Completions", "OpenAI Responses", "Anthropic", "Google Gemini"],
			AiDraftDefaults.Providers.Select(AiDraftDefaults.DisplayName));
		Assert.Equal("custom-x", AiDraftDefaults.DisplayName("custom-x"));
	}

	[Fact]
	public void 四个协议都有默认地址和密钥提示()
	{
		foreach (string provider in AiDraftDefaults.Providers)
		{
			Assert.StartsWith("https://", AiDraftDefaults.DefaultBaseUrl(provider), StringComparison.Ordinal);
			Assert.NotEmpty(AiDraftDefaults.ApiKeyHint(provider));
		}
	}
}
