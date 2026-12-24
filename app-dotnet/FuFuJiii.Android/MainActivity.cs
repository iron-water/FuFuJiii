using System.Text;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using FuFuCode.Core.Backend;
using FuFuJiii.Android.Device;
using FuFuJiii.Android.Storage;
using FuFuJiii.Core.Agent;
using FuFuJiii.Core.Storage;
using Orientation = Android.Widget.Orientation;

namespace FuFuJiii.Android;

[Activity(Label = "FuFuJiii", MainLauncher = true, Exported = true,
    ConfigurationChanges = ConfigChanges.KeyboardHidden | ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
public sealed partial class MainActivity : Activity
{
    private enum Page { Chat, Workspace, Settings }

    private readonly Dictionary<Page, (LinearLayout Item, TextView Title, Glyph Icon)> _tabs = [];

    private AndroidAppHost _host = null!;
    private UiKit _ui = null!;
    private WorkspacePageController _workspace = null!;
    private AndroidAgentHost Agent => _host.Agent;
    private global::FuFuJiii.Core.Remote.RemoteHostController Remote => _host.Remote;
    private readonly Dictionary<(string? Host, string? Session), string> _drafts = [];
    private (string? Host, string? Session) _composerTarget;
    private Button _remoteBtn = null!;
    internal const string OpenChatAction = "io.fufujiii.dotnet.preview.OPEN_CHAT";
    private ModelProtocolKind _selectedProtocol = ModelProtocolKind.OpenAiCompatible;
    private Page _selectedPage = Page.Chat;
    private bool _foreground;
    private bool _destroyed;
    private bool _applyingModel;
    private bool _loaded;
    private int _renderPending;
    private AlertDialog? _approval;
    private string? _approvalId;
    private readonly CancellationTokenSource _activityLifetime = new();

    private ScrollView _scroll = null!;
    private LinearLayout _messages = null!;
    private LinearLayout _welcome = null!;
    private EditText _input = null!;
    private TextView _mode = null!;
    private TextView _status = null!;
    private TextView? _assistantBubble;
    private Button _historyBtn = null!;
    private Button _newChatBtn = null!;
    private Button _actionBtn = null!;
    private LinearLayout _chatPage = null!;
    private SettingsPageController _settings = null!;
    private SettingsBackCallback? _settingsBackCallback;
    private bool _settingsBackRegistered;

    private TextView _settingsStatus = null!;
    private TextView _catalogStatus = null!;
    private TextView _savedKeyStatus = null!;
    private EditText _endpointInput = null!;
    private EditText _modelIdInput = null!;
    private Button _chooseModelButton = null!;
    private EditText _apiKeyInput = null!;
    private CheckBox _rememberKeyBox = null!;
    private CheckBox? _tailscaleModelBox;
    private CheckBox _appendV1Box = null!;
    private readonly Dictionary<ModelProtocolKind, Button> _protocolButtons = [];
    private IReadOnlyList<MinisModelEntry> _modelCatalog = [];
    private string? _catalogEndpoint;
    private ModelProtocolKind _catalogProtocol;
    private bool CatalogMatches(string endpoint) => _catalogEndpoint == endpoint && _catalogProtocol == _selectedProtocol;
    private string _providerLabel = "手动配置";
    private const int ImportMinisConfigRequestCode = 4201;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _host = AndroidAppHost.Get(this);
        _ui = new UiKit(this);

        Window!.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateAlwaysHidden);
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            Window.SetStatusBarColor(_ui.Colors.Background);
            Window.SetNavigationBarColor(_ui.Colors.Background);
        }

        BuildScreen();

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            const WindowInsetsControllerAppearance bars =
                WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars;
            Window.InsetsController?.SetSystemBarsAppearance(0, (int)bars);
        }

        SetRunning(false);
        _settings.Restore(savedInstanceState?.GetString("settingsRoute"));
        SwitchPage(savedInstanceState?.GetString("page") is { } pageName
            && Enum.TryParse<Page>(pageName, out var page) ? page : Page.Chat);
        RestoreModelSettings();
    }

    protected override async void OnStart()
    {
        base.OnStart();
        _foreground = true;
        Agent.ViewVisible(true);
        Agent.Changed += QueueRender;
        Agent.Turn.Changed += QueueRender;
        Agent.Approvals.Changed += QueueRender;
        Remote.Changed += QueueRender;
        _ = RestoreRemoteAsync();
        _assistantBubble = null;
        if (!Supervision.AndroidSupervisionService.SyncServiceState(this, _host.SupervisionStore.GetSnapshot().Enabled))
            Toast.MakeText(this, "前台服务启动失败，后台运行和提醒可能中断。", ToastLength.Long)?.Show();
        await Agent.InitializeAsync();
        if (_destroyed || !_foreground) return;
        _loaded = true;
        RenderChat();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !_host.Permissions.HasNotifications())
        {
            var prefs = GetSharedPreferences("notification-request", FileCreationMode.Private);
            if (prefs?.GetBoolean("requested", false) == false)
            {
                prefs.Edit()?.PutBoolean("requested", true)?.Apply();
                RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 4202);
            }
        }
    }

    private async Task RestoreRemoteAsync()
    {
        try { await Remote.InitializeAsync(); }
        catch (Exception)
        {
            if (!_destroyed && _foreground)
                Toast.MakeText(this, "无法读取远端配对，已保留本机对话与配对记录。", ToastLength.Long)?.Show();
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.Action == OpenChatAction) SwitchPage(Page.Chat);
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (_selectedPage == Page.Settings)
            _settings.Refresh();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        outState.PutString("page", _selectedPage.ToString());
        outState.PutString("settingsRoute", _settings.Route.ToString());
        base.OnSaveInstanceState(outState);
    }

    public override void OnBackPressed()
    {
        if (!GoBackInSettings())
#pragma warning disable CA1422 // Framework entry point on Android 12 and older.
            base.OnBackPressed();
#pragma warning restore CA1422
    }

    private bool GoBackInSettings() => _selectedPage == Page.Settings && _settings.GoBack();

    private void UpdateSettingsBackCallback()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return;

        var needed = _selectedPage == Page.Settings && _settings.CanGoBack;
        if (_settingsBackRegistered == needed)
            return;

        var dispatcher = OnBackInvokedDispatcher;
        if (dispatcher is null)
            return;
        _settingsBackCallback ??= new SettingsBackCallback(() => GoBackInSettings());
        if (needed)
            dispatcher.RegisterOnBackInvokedCallback(0, _settingsBackCallback);
        else
            dispatcher.UnregisterOnBackInvokedCallback(_settingsBackCallback);
        _settingsBackRegistered = needed;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    private sealed class SettingsBackCallback(Action back) : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => back();
    }

    protected override void OnStop()
    {
        _foreground = false;
        Agent.Changed -= QueueRender;
        Agent.Turn.Changed -= QueueRender;
        Agent.Approvals.Changed -= QueueRender;
        Remote.Changed -= QueueRender;
        DismissRemoteDialog();
        DismissApproval();
        Agent.ViewVisible(false);
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        _destroyed = true;
        _workspace?.Detach();
        _activityLifetime.Cancel();
        _activityLifetime.Dispose();
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && _settingsBackRegistered && _settingsBackCallback is not null)
            OnBackInvokedDispatcher?.UnregisterOnBackInvokedCallback(_settingsBackCallback);
        base.OnDestroy();
    }

    private void BuildScreen()
    {
        var root = _ui.Column();
        root.SetPadding(_ui.Dp(16), _ui.Dp(10), _ui.Dp(16), _ui.Dp(10));
        if (OperatingSystem.IsAndroidVersionAtLeast(35))
            root.SetOnApplyWindowInsetsListener(new ChatInsets(_ui.Dp(16), _ui.Dp(10), _ui.Dp(10)));
        root.Background = new GradientDrawable(GradientDrawable.Orientation.TopBottom,
            [Color.ParseColor("#151E18"), _ui.Colors.Background, _ui.Colors.Background]);

        var pages = new FrameLayout(this);
        _chatPage = BuildChatPage();
        _workspace = new WorkspacePageController(this, _ui, _host);
        var modelForm = BuildModelSettings();
        _settings = new SettingsPageController(this, _ui, _host, modelForm, BuildCredentialSettings,
            ShowHistoryDialog, UpdateSettingsBackCallback, DisconnectTailscaleModel);

        foreach (var page in new View[] { _chatPage, _workspace.RootView, _settings.RootView })
            pages.AddView(page, new FrameLayout.LayoutParams(-1, -1));

        root.AddView(pages, new LinearLayout.LayoutParams(-1, 0, 1));
        root.AddView(BuildNavigation(), new LinearLayout.LayoutParams(-1, _ui.Dp(58)) { TopMargin = _ui.Dp(9) });
        root.FocusableInTouchMode = true;
        SetContentView(root);
        if (OperatingSystem.IsAndroidVersionAtLeast(35))
            root.RequestApplyInsets();
    }

    private LinearLayout BuildChatPage()
    {
        var page = _ui.Column();

        var header = _ui.Row();
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(0, _ui.Dp(2), 0, _ui.Dp(8));

        var badge = new FrameLayout(this) { Background = _ui.Pill(_ui.Colors.AccentSoft, 14, _ui.Colors.Hairline) };
        badge.AddView(new Glyph(this, "mark", _ui.Colors.Mint), new FrameLayout.LayoutParams(-1, -1));
        header.AddView(badge, new LinearLayout.LayoutParams(_ui.Dp(40), _ui.Dp(40)) { RightMargin = _ui.Dp(10) });

        var titleCol = _ui.Column();
        titleCol.AddView(_ui.Label("FuFuJiii", 18, _ui.Colors.Ink, TypefaceStyle.Bold));
        _mode = _ui.Label("离线验证", 12, _ui.Colors.Muted);
        _mode.SetSingleLine(true);
        _mode.Ellipsize = TextUtils.TruncateAt.End;
        titleCol.AddView(_mode);
        header.AddView(titleCol, new LinearLayout.LayoutParams(0, -2, 1));

        _remoteBtn = _ui.ActionButton("远端", onClick: (_, _) => ShowRemoteHosts());
        _remoteBtn.ContentDescription = "远端宿主与会话";
        header.AddView(_remoteBtn, _ui.Wrap(4));
        _historyBtn = _ui.ActionButton("项目", onClick: (_, _) => ShowHistoryDialog());
        header.AddView(_historyBtn, _ui.Wrap(8));

        _newChatBtn = new Button(this) { Text = "+", ContentDescription = "在当前项目中新建对话" };
        _newChatBtn.SetAllCaps(false);
        _newChatBtn.SetTextSize(ComplexUnitType.Sp, 20);
        _newChatBtn.SetTextColor(_ui.Colors.Ink);
        _newChatBtn.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 99, _ui.Colors.Hairline);
        _newChatBtn.SetPadding(0, 0, 0, 0);
        _newChatBtn.Click += (_, _) => StartNewConversation();
        header.AddView(_newChatBtn, new LinearLayout.LayoutParams(_ui.Dp(40), _ui.Dp(40)));

        page.AddView(header, _ui.FillWidth());

        _scroll = new ScrollView(this) { FillViewport = true, VerticalScrollBarEnabled = false };
        var scrollBody = _ui.Column();
        _welcome = BuildWelcome();
        _messages = _ui.Column();
        _messages.SetPadding(0, _ui.Dp(4), 0, _ui.Dp(8));
        scrollBody.AddView(_welcome, _ui.FillWidth());
        scrollBody.AddView(_messages, _ui.FillWidth());
        _scroll.AddView(scrollBody, new FrameLayout.LayoutParams(-1, -2));
        page.AddView(_scroll, new LinearLayout.LayoutParams(-1, 0, 1));

        _status = _ui.Label("", 12, _ui.Colors.Mint);
        _status.Visibility = ViewStates.Gone;
        page.AddView(_status, _ui.FillWidth(4, 4));

        var composer = _ui.Row();
        composer.SetGravity(GravityFlags.CenterVertical);
        composer.Background = _ui.Pill(_ui.Colors.Surface, 28, _ui.Colors.Hairline);
        composer.SetPadding(_ui.Dp(16), _ui.Dp(6), _ui.Dp(7), _ui.Dp(6));

        _input = new EditText(this)
        {
            Hint = "发消息给 FuFuJiii",
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
        };
        _input.SetMaxLines(4);
        _input.SetBackgroundColor(Color.Transparent);
        _input.SetTextColor(_ui.Colors.Ink);
        _input.SetHintTextColor(_ui.Colors.Muted);
        _input.SetTextSize(ComplexUnitType.Sp, 15f);
        _input.SetPadding(0, _ui.Dp(6), _ui.Dp(8), _ui.Dp(6));
        composer.AddView(_input, new LinearLayout.LayoutParams(0, -2, 1));

        _actionBtn = new Button(this) { Text = "↑" };
        _actionBtn.SetAllCaps(false);
        _actionBtn.SetTextSize(ComplexUnitType.Sp, 18);
        _actionBtn.SetTextColor(_ui.Colors.MintDark);
        _actionBtn.Background = _ui.Pill(_ui.Colors.Mint, 99);
        _actionBtn.SetPadding(0, 0, 0, 0);
        _actionBtn.Click += OnSendOrStop;
        composer.AddView(_actionBtn, new LinearLayout.LayoutParams(_ui.Dp(42), _ui.Dp(42)));

        page.AddView(composer, _ui.FillWidth(6, 0));
        return page;
    }

    private LinearLayout BuildWelcome()
    {
        var box = _ui.Column();
        box.SetPadding(_ui.Dp(4), _ui.Dp(26), _ui.Dp(4), _ui.Dp(12));

        var iconWrap = new FrameLayout(this) { Background = _ui.Pill(_ui.Colors.AccentSoft, 18, _ui.Colors.Hairline) };
        iconWrap.AddView(new Glyph(this, "mark", _ui.Colors.Mint), new FrameLayout.LayoutParams(-1, -1));
        box.AddView(iconWrap, new LinearLayout.LayoutParams(_ui.Dp(58), _ui.Dp(58)) { BottomMargin = _ui.Dp(18) });

        box.AddView(_ui.Label("想处理什么？", 28, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 6));
        box.AddView(_ui.Label("查看设备状态、整理监督规则，或在本机运行 Python。", 14.5f, _ui.Colors.Muted), _ui.FillWidth(0, 18));

        void AddPromptChip(string label, string prompt)
        {
            var btn = _ui.ActionButton(label, onClick: (_, _) =>
            {
                _input.Text = prompt;
                SendCurrentInput();
            });
            btn.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 20, _ui.Colors.Hairline);
            btn.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
            box.AddView(btn, _ui.FillWidth(0, 8));
        }

        AddPromptChip("把「明早读书」设为本机监督规则", FuFuJiiiOfflineDemoModel.DemoSupervisionPrompt);
        AddPromptChip("新建项目示例文件并回读", FuFuJiiiOfflineDemoModel.DemoProjectPrompt);
        AddPromptChip("检查沙盒并用 Python 计算 6*7", FuFuJiiiOfflineDemoModel.DemoSandboxPrompt);
        AddPromptChip("查看设备权限、今日使用、Momentum 与 Shizuku", FuFuJiiiOfflineDemoModel.DemoDevicePrompt);
        AddPromptChip("查看定时提醒", "/reminders");
        box.AddView(_ui.Label("输入 /remind +15m 起身活动 即可创建本地提醒。", 12.5f, _ui.Colors.Muted), _ui.FillWidth(0, 8));
        return box;
    }

    private View BuildModelSettings()
    {
        var body = _ui.Column();

        var card = _ui.Card();
        card.AddView(_ui.Label("接口协议", 14, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 6));
        void AddProto(ModelProtocolKind kind, string title)
        {
            var btn = _ui.ActionButton(title, primary: kind == _selectedProtocol, onClick: (_, _) => SelectProtocol(kind));
            _protocolButtons[kind] = btn;
            card.AddView(btn, _ui.FillWidth(0, 6));
        }
        AddProto(ModelProtocolKind.OpenAiCompatible, "OpenAI Chat Completions");
        AddProto(ModelProtocolKind.OpenAiResponses, "OpenAI Responses");
        AddProto(ModelProtocolKind.AnthropicMessages, "Anthropic Messages");
        AddProto(ModelProtocolKind.GoogleGemini, "Google Gemini");
        card.AddView(_ui.Label("模型端点（HTTPS 或回环 HTTP）", 13, _ui.Colors.Muted), _ui.FillWidth(8, 4));
        _endpointInput = _ui.InputBox("https://api.openai.com/v1", inputType: InputTypes.ClassText | InputTypes.TextVariationUri);
        _endpointInput.TextChanged += (_, _) =>
        {
            ClearCredentialInput();
            UpdateModelChooser();
        };
        card.AddView(_endpointInput, _ui.FillWidth(0, 10));

        var importRow = _ui.Row();
        importRow.AddView(_ui.ActionButton("导入 Minis JSON", onClick: (_, _) => ImportMinisConfig()), new LinearLayout.LayoutParams(0, -2, 1));
        importRow.AddView(_ui.ActionButton("刷新模型目录", onClick: RefreshModelCatalog), new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = _ui.Dp(6) });
        card.AddView(importRow, _ui.FillWidth(0, 6));

        _catalogStatus = _ui.Label("可导入 Minis 导出的提供商配置，也可直接填写端点。", 12.5f, _ui.Colors.Muted);
        card.AddView(_catalogStatus, _ui.FillWidth(0, 6));

        card.AddView(_ui.Label("模型 ID", 13, _ui.Colors.Muted), _ui.FillWidth(0, 4));
        _modelIdInput = _ui.InputBox("gpt-4o-mini / claude-sonnet-4-5", "");
        card.AddView(_modelIdInput, _ui.FillWidth(0, 10));

        _chooseModelButton = _ui.ActionButton("从目录选择模型", onClick: (_, _) => ChooseModel());
        card.AddView(_chooseModelButton, _ui.FillWidth(0, 6));

        _appendV1Box = new CheckBox(this)
        {
            Text = "端点后自动补 /v1（Minis 的 appendV1Suffix）",
            Checked = false,
        };
        _appendV1Box.SetTextColor(_ui.Colors.Ink);
        _appendV1Box.SetTextSize(ComplexUnitType.Sp, 13f);
        _appendV1Box.CheckedChange += (_, _) => UpdateModelChooser();
        card.AddView(_appendV1Box, _ui.FillWidth(0, 6));

        card.AddView(_ui.Label("API 密钥", 13, _ui.Colors.Muted), _ui.FillWidth(0, 4));
        _apiKeyInput = _ui.InputBox("填写 API 密钥", "", InputTypes.ClassText | InputTypes.TextVariationPassword);
        _apiKeyInput.ImportantForAutofill = ImportantForAutofill.No;
        _apiKeyInput.SaveEnabled = false;
        card.AddView(_apiKeyInput, _ui.FillWidth(0, 8));

        _rememberKeyBox = new CheckBox(this)
        {
            Text = "在本机加密保存密钥",
            Checked = false,
        };
        _rememberKeyBox.SetTextColor(_ui.Colors.Ink);
        _rememberKeyBox.SetTextSize(ComplexUnitType.Sp, 13f);
        card.AddView(_rememberKeyBox, _ui.FillWidth(0, 10));
        if (_host.Tailscale.Available)
        {
            _tailscaleModelBox = new CheckBox(this) { Text = "经由应用内 Tailscale 连接模型" };
            _tailscaleModelBox.SetTextColor(_ui.Colors.Ink);
            _tailscaleModelBox.SetTextSize(ComplexUnitType.Sp, 13f);
            card.AddView(_tailscaleModelBox, _ui.FillWidth(0, 10));
        }

        card.AddView(_ui.ActionButton("使用此模型", primary: true, onClick: OnConnectModel), _ui.FillWidth(0, 6));
        card.AddView(_ui.ActionButton("切回离线验证", onClick: async (_, _) =>
        {
            if (ModelChangeBlocked()) return;
            try
            {
                await Agent.ConnectAsync(null, "", true, false);
                if (_destroyed) return;
                _settingsStatus.Text = "已切回离线验证模式。";
                SwitchPage(Page.Chat);
            }
            catch (Exception ex) { if (!_destroyed) _settingsStatus.Text = $"切换失败（{ex.GetType().Name}）。"; }
        }), _ui.FillWidth(0, 10));

        _settingsStatus = _ui.Label("", 12.5f, _ui.Colors.Mint);
        card.AddView(_settingsStatus, _ui.FillWidth());
        body.AddView(card);
        return body;
    }

    private View BuildCredentialSettings()
    {
        var card = _ui.Card();
        _savedKeyStatus = _ui.Label("", 14, _ui.Colors.Muted);
        card.AddView(_savedKeyStatus, _ui.FillWidth(0, 10));
        UpdateSavedKeyStatus();
        card.AddView(_ui.ActionButton("清除本机保存的密钥", danger: true, onClick: (_, _) =>
        {
            if (ModelChangeBlocked()) return;
            try
            {
                _host.SecretStore.ForgetApiKey();
                _apiKeyInput.Text = "";
                _rememberKeyBox.Checked = false;
                UpdateSavedKeyStatus();
            }
            catch (Exception ex)
            {
                _savedKeyStatus.Text = $"清除密钥失败 · {ex.Message}";
            }
        }), _ui.FillWidth());
        return card;
    }

    private void UpdateSavedKeyStatus()
    {
        if (_savedKeyStatus is null)
            return;
        _savedKeyStatus.Text =
            string.IsNullOrEmpty(_host.SecretStore.ReadApiKey()) ? "没有本机保存的 API 密钥。" : "API 密钥已通过 Android Keystore 加密保存。";
    }

    private LinearLayout BuildNavigation()
    {
        var bar = _ui.Row();
        bar.Background = _ui.Pill(_ui.Colors.Surface, 30, _ui.Colors.Hairline);
        bar.SetPadding(_ui.Dp(5), _ui.Dp(5), _ui.Dp(5), _ui.Dp(5));

        void AddTab(Page page, string iconShape, string label)
        {
            var item = _ui.Row();
            item.SetGravity(GravityFlags.Center);
            item.Click += (_, _) => SwitchPage(page);
            var icon = new Glyph(this, iconShape, _ui.Colors.Muted);
            var title = _ui.Label(label, 13.5f, _ui.Colors.Muted, TypefaceStyle.Bold);
            item.AddView(icon, new LinearLayout.LayoutParams(_ui.Dp(18), _ui.Dp(18)) { RightMargin = _ui.Dp(6) });
            item.AddView(title);
            bar.AddView(item, new LinearLayout.LayoutParams(0, -1, 1));
            _tabs[page] = (item, title, icon);
        }

        AddTab(Page.Chat, "chat", "对话");
        AddTab(Page.Workspace, "workspace", "工作台");
        AddTab(Page.Settings, "settings", "设置");
        return bar;
    }

    private void ClearCredentialInput()
    {
        // A credential restored for one provider must not follow edits to its destination.
        if (_apiKeyInput is null || string.IsNullOrEmpty(_apiKeyInput.Text)) return;
        _apiKeyInput.Text = "";
        _rememberKeyBox.Checked = false;
    }

    private void SelectProtocol(ModelProtocolKind kind)
    {
        if (kind != _selectedProtocol) ClearCredentialInput();
        _selectedProtocol = kind;
        _appendV1Box.Enabled = kind != ModelProtocolKind.GoogleGemini;
        if (!_appendV1Box.Enabled) _appendV1Box.Checked = false;
        foreach (var (k, btn) in _protocolButtons)
        {
            var active = k == kind;
            btn.Background = _ui.Pill(active ? _ui.Colors.Mint : _ui.Colors.AccentSoft, 99);
            btn.SetTextColor(active ? _ui.Colors.MintDark : _ui.Colors.Ink);
        }
        _endpointInput.Hint = kind switch
        {
            ModelProtocolKind.GoogleGemini => "https://generativelanguage.googleapis.com/v1beta",
            ModelProtocolKind.AnthropicMessages => "https://api.anthropic.com",
            ModelProtocolKind.OpenAiResponses => "https://api.openai.com/v1",
            _ => "https://api.openai.com/v1",
        };
        UpdateModelChooser();
    }

    private string ModelEndpointInput => string.IsNullOrWhiteSpace(_endpointInput.Text)
        ? _endpointInput.Hint ?? ""
        : _endpointInput.Text.Trim();

    private async void OnConnectModel(object? sender, EventArgs e)
    {
        if (ModelChangeBlocked()) return;
        var modelId = _modelIdInput.Text?.Trim() ?? "";
        var apiKey = _apiKeyInput.Text?.Trim() ?? "";
        if (modelId.Length == 0)
        {
            _settingsStatus.Text = "请填写 HTTPS 或本机回环端点及模型 ID。";
            return;
        }

        try
        {
            var endpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput);
            var effective = FuFuJiiiModelEndpoint.NormalizeBaseUrl(endpoint, _appendV1Box.Checked);
            var connection = new StoredModelConnection(endpoint, modelId, _selectedProtocol,
                CatalogMatches(effective) ? _providerLabel : "手动配置", _appendV1Box.Checked,
                _tailscaleModelBox?.Checked == true, apiKey.Length != 0, true,
                CatalogMatches(effective) ? _modelCatalog : []);
            await ActivateModelAsync(connection, apiKey, save: true, rememberKey: _rememberKeyBox.Checked);
        }
        catch (ArgumentException ex)
        {
            _settingsStatus.Text = ex.Message;
        }
    }

    private async Task ActivateModelAsync(StoredModelConnection connection, string apiKey, bool save, bool rememberKey = false)
    {
        _applyingModel = true;
        try
        {
            await Agent.ConnectAsync(connection, apiKey, save, rememberKey);
            if (_destroyed) return;
            UpdateSavedKeyStatus();
            _settingsStatus.Text = $"当前使用 {connection.ModelId}";
            if (save) SwitchPage(Page.Chat);
        }
        catch (Exception ex)
        {
            if (!_destroyed) _settingsStatus.Text = $"无法启用模型（{ex.GetType().Name}），请检查连接配置。";
        }
        finally { _applyingModel = false; }
    }
    private void ImportMinisConfig()
    {
        if (ModelChangeBlocked()) return;
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/json", "application/octet-stream", "text/plain" });
        try
        {
            StartActivityForResult(intent, ImportMinisConfigRequestCode);
        }
        catch (ActivityNotFoundException)
        {
            _catalogStatus.Text = "此设备没有可用的文件选择器。";
        }
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != ImportMinisConfigRequestCode || resultCode != Result.Ok || data?.Data is null || ModelChangeBlocked())
            return;
        var uri = data.Data;
        var token = _activityLifetime.Token;
        _applyingModel = true;
        try
        {
            var config = await Task.Run(async () =>
            {
                using var stream = ContentResolver?.OpenInputStream(uri)
                    ?? throw new IOException("无法读取所选文件。");
                using var reader = new StreamReader(stream);
                var json = await reader.ReadToEndAsync(token);
                return MinisProviderConfigParser.Parse(json);
            }, token);
            if (!_destroyed)
                ApplyMinisConfig(config);
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                _catalogStatus.Text = $"Minis 配置导入失败：{ex.Message}";
        }
        finally
        {
            _applyingModel = false;
        }
    }

    private void ApplyMinisConfig(MinisProviderConfig config)
    {
        SelectProtocol(config.Protocol);
        _providerLabel = config.Label;
        _appendV1Box.Checked = config.AppendV1Suffix;
        _endpointInput.Text = config.CustomBaseUrl ?? config.EffectiveBaseUrl;
        _catalogEndpoint = config.EffectiveBaseUrl;
        _catalogProtocol = config.Protocol;
        _modelCatalog = config.Models;
        _modelIdInput.Text = _modelCatalog.FirstOrDefault(model => !model.IsHidden)?.ModelId ?? "";
        _apiKeyInput.Text = config.ApiKey ?? "";
        _rememberKeyBox.Checked = false;
        UpdateModelChooser();
        _catalogStatus.Text = $"{config.Label} · 已导入 {_modelCatalog.Count(model => !model.IsHidden)} 个可选模型";
    }

    private async void RefreshModelCatalog(object? sender, EventArgs e)
    {
        if (ModelChangeBlocked())
            return;
        _applyingModel = true;
        try
        {
            var endpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput, _appendV1Box.Checked);
            var key = _apiKeyInput.Text?.Trim();
            var protocol = _selectedProtocol;
            var token = _activityLifetime.Token;
            var proxy = _tailscaleModelBox?.Checked == true ? await _host.Tailscale.CreateModelProxyAsync() : null;
            var catalog = await FuFuJiiiModelClientFactory.FetchModelsAsync(protocol, endpoint, key, proxy, token);
            if (_destroyed || protocol != _selectedProtocol
                || endpoint != FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput, _appendV1Box.Checked))
                return;
            var saved = CatalogMatches(endpoint)
                ? _modelCatalog.ToDictionary(model => model.ModelId, StringComparer.Ordinal)
                : new Dictionary<string, MinisModelEntry>(StringComparer.Ordinal);
            foreach (var model in catalog)
                saved[model.ModelId] = saved.TryGetValue(model.ModelId, out var oldModel)
                    ? model with { IsHidden = oldModel.IsHidden, DisplayName = oldModel.DisplayName } : model;
            if (!CatalogMatches(endpoint)) _providerLabel = "手动配置";
            _modelCatalog = saved.Values.ToArray();
            _catalogEndpoint = endpoint;
            _catalogProtocol = protocol;
            UpdateModelChooser();
            _catalogStatus.Text = $"网关返回 {catalog.Count} 个模型。";
        }
        catch (Exception ex)
        {
            if (!_destroyed)
                _catalogStatus.Text = $"模型目录刷新失败：{ex.Message}";
        }
        finally
        {
            _applyingModel = false;
        }
    }

    private void RestoreModelSettings()
    {
        var stored = _host.SecretStore.ReadConnection();
        if (stored?.Endpoint is null || string.IsNullOrWhiteSpace(stored.ModelId))
            return;
        try
        {
            _catalogEndpoint = FuFuJiiiModelEndpoint.NormalizeBaseUrl(stored.Endpoint, stored.AppendV1Suffix);
            _catalogProtocol = stored.Protocol;
            _providerLabel = stored.ProviderLabel;
            _modelCatalog = stored.Models ?? [];
            SelectProtocol(stored.Protocol);
            _appendV1Box.Checked = stored.AppendV1Suffix;
            _endpointInput.Text = stored.Endpoint;
            _apiKeyInput.Text = _host.SecretStore.ReadApiKey() ?? "";
            _rememberKeyBox.Checked = !string.IsNullOrEmpty(_apiKeyInput.Text);
            _modelIdInput.Text = stored.ModelId;
            if (_tailscaleModelBox is not null)
                _tailscaleModelBox.Checked = stored.RouteThroughTailscale;
            UpdateModelChooser();
            _catalogStatus.Text = $"已恢复 {_providerLabel} 配置。";
            if (stored.Active && stored.RequiresKey && string.IsNullOrEmpty(_apiKeyInput.Text))
                _settingsStatus.Text = "请重新填写 API 密钥，再启用此模型。";
        }
        catch (ArgumentException)
        {
            _settingsStatus.Text = "保存的模型端点无法恢复，请重新填写。";
        }
    }

    private void UpdateModelChooser()
    {
        if (_chooseModelButton is null)
            return;
        var count = VisibleModelCatalog().Length;
        _chooseModelButton.Enabled = count > 0;
        _chooseModelButton.Text = count == 0 ? "从目录选择模型" : $"从目录选择模型（{count} 个）";
    }

    private MinisModelEntry[] VisibleModelCatalog()
    {
        if (_catalogEndpoint is null)
            return [];
        try
        {
            if (CatalogMatches(FuFuJiiiModelEndpoint.NormalizeBaseUrl(ModelEndpointInput, _appendV1Box.Checked)))
                return _modelCatalog.Where(model => !model.IsHidden).ToArray();
        }
        catch (ArgumentException)
        {
            // The address field can be incomplete while the user is editing it.
        }
        return [];
    }

    private void ChooseModel()
    {
        var models = VisibleModelCatalog();
        if (models.Length == 0)
            return;

        var labels = models.Select(model =>
            string.Equals(model.DisplayName, model.ModelId, StringComparison.Ordinal)
                ? model.ModelId
                : $"{model.DisplayName}\n{model.ModelId}").ToArray();
        new AlertDialog.Builder(this)!
            .SetTitle("选择模型")!
            .SetItems(labels, (_, args) =>
            {
                var model = models[args.Which];
                _modelIdInput.Text = model.ModelId;
                var context = model.ContextLength is > 0 ? $"上下文 {model.ContextLength:N0}" : "上下文未知";
                var images = model.SupportsImages switch { true => "支持图片", false => "不支持图片", null => "图片能力未知" };
                _catalogStatus.Text = $"{model.DisplayName} · {context} · {images}";
            })!
            .SetNegativeButton("关闭", (_, _) => { })!
            .Show();
    }

    private bool ModelChangeBlocked()
    {
        if (_applyingModel)
        {
            _settingsStatus.Text = "模型配置处理中。";
            return true;
        }
        if (_loaded && !Agent.Turn.Running) return false;
        _settingsStatus.Text = "请等本轮回复结束，或在对话页停止生成后再切换模型。";
        return true;
    }

    private async Task<bool> DisconnectTailscaleModel()
    {
        if (ModelChangeBlocked()) return false;
        if (Agent.UsesTailscale)
        {
            try { await Agent.ConnectAsync(null, "", false, false); }
            catch (Exception) { return false; }
            if (!_destroyed) _settingsStatus.Text = "Tailscale 已断开。重新连接节点后可再次使用该模型。";
        }
        return true;
    }
    private void SwitchPage(Page page)
    {
        if (page != Page.Settings && _selectedPage == Page.Settings)
            _settings.HideKeyboard();
        _selectedPage = page;
        if (page != Page.Chat) DismissRemoteDialog();
        else if (_foreground && _loaded) QueueRender();
        _chatPage.Visibility = page == Page.Chat ? ViewStates.Visible : ViewStates.Gone;
        _workspace.RootView.Visibility = page == Page.Workspace ? ViewStates.Visible : ViewStates.Gone;
        _settings.RootView.Visibility = page == Page.Settings ? ViewStates.Visible : ViewStates.Gone;
        UpdateSettingsBackCallback();

        foreach (var (key, entry) in _tabs)
        {
            var active = key == page;
            entry.Item.Background = active ? _ui.Pill(_ui.Colors.AccentSoft, 24) : null;
            var fg = active ? _ui.Colors.Ink : _ui.Colors.Muted;
            entry.Title.SetTextColor(fg);
            entry.Icon.SetColor(active ? _ui.Colors.Mint : _ui.Colors.Muted);
        }
        if (page == Page.Workspace)
            _workspace.RefreshAll();
        else if (page == Page.Settings)
            _settings.Refresh();
    }

    private void AddUserBubble(string text)
    {
        var wrap = _ui.Row();
        wrap.SetGravity(GravityFlags.Right);
        var bubble = _ui.Label(text, 15f, _ui.Colors.Ink);
        bubble.Background = _ui.Pill(_ui.Colors.AccentSoft, 20);
        bubble.SetPadding(_ui.Dp(14), _ui.Dp(10), _ui.Dp(14), _ui.Dp(10));
        wrap.AddView(bubble, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = _ui.Dp(48), BottomMargin = _ui.Dp(10) });
        _messages.AddView(wrap, _ui.FillWidth());
    }

    private void AddAssistantBubble(string text)
    {
        var bubble = _ui.Label(text, 15f, _ui.Colors.Ink);
        bubble.SetLineSpacing(0, 1.28f);
        bubble.SetPadding(_ui.Dp(4), _ui.Dp(6), _ui.Dp(4), _ui.Dp(12));
        _messages.AddView(bubble, _ui.FillWidth());
    }

    private void AddStaticToolBubble(string toolName, bool ok, string summary)
    {
        var card = _ui.Label($"{(ok ? "✓" : "✗")} {toolName} · {summary}", 12.5f, ok ? _ui.Colors.Mint : _ui.Colors.DangerText);
        card.Background = _ui.Pill(_ui.Colors.Surface, 14, _ui.Colors.Hairline);
        card.SetPadding(_ui.Dp(12), _ui.Dp(8), _ui.Dp(12), _ui.Dp(8));
        _messages.AddView(card, _ui.FillWidth(0, 8));
    }

    private void SetRunning(bool running)
    {
        _actionBtn.Text = running ? "■" : "↑";
        _actionBtn.Enabled = running || Agent.Ready;
        _status.Visibility = running ? ViewStates.Visible : ViewStates.Gone;
        _status.Text = running ? "正在处理本机工具与生成答复…" : "";
        _newChatBtn.Enabled = _loaded && !running;
        _historyBtn.Enabled = _loaded && !running;
        _remoteBtn.Enabled = _loaded && !running;
    }

    private void ScrollToBottom() => _scroll.Post(() => _scroll.FullScroll(FocusSearchDirection.Down));

    [System.Runtime.Versioning.SupportedOSPlatform("android30.0")]
    private sealed class ChatInsets(int side, int topPad, int bottomPad) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            var ime = insets.GetInsets(WindowInsets.Type.Ime());
            var bottom = Math.Max(bars.Bottom, ime.Bottom) + bottomPad;
            v.SetPadding(side + bars.Left, topPad + bars.Top, side + bars.Right, bottom);
            return WindowInsets.Consumed;
        }
    }
}
