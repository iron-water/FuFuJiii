using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using FuFuJiii.Android.Device;
using FuFuJiii.Core.Shizuku;

namespace FuFuJiii.Android;

internal sealed class SettingsPageController
{
    internal enum Destination
    {
        Home, Models, ModelConnection, Credentials, Device, AndroidPermissions, Shizuku, Sandbox,
        Data, History, WellbeingBackup, Network, Tailscale,
    }

    private static readonly (string Key, string Title)[] Permissions =
    [
        ("usageAccess", "使用情况访问"),
        ("notifications", "通知"),
        ("overlay", "悬浮窗"),
        ("exactAlarms", "精确闹钟"),
    ];

    private static readonly (string Key, string Title)[] ShizukuCapabilities =
    [
        ("notifications", "通知"),
        ("usageAccess", "使用情况访问"),
        ("overlay", "悬浮窗"),
        ("exactAlarms", "精确闹钟"),
    ];

    private readonly Activity _activity;
    private readonly UiKit _ui;
    private readonly AndroidAppHost _host;
    private readonly View _modelForm;
    private readonly Func<View> _credentialForm;
    private readonly Action _showHistory;
    private readonly Action _onRouteChanged;
    private readonly Func<Task<bool>> _disconnectTailscaleModel;
    private readonly LinearLayout _header;
    private readonly ScrollView _scroll;
    private readonly LinearLayout _body;
    private Action? _refresh;

    public View RootView { get; }
    public Destination Route { get; private set; }
    public bool CanGoBack => Route != Destination.Home;

    public SettingsPageController(Activity activity, UiKit ui, AndroidAppHost host, View modelForm,
        Func<View> credentialForm, Action showHistory, Action onRouteChanged, Func<Task<bool>> disconnectTailscaleModel)
    {
        _activity = activity;
        _ui = ui;
        _host = host;
        _modelForm = modelForm;
        _credentialForm = credentialForm;
        _showHistory = showHistory;
        _onRouteChanged = onRouteChanged;
        _disconnectTailscaleModel = disconnectTailscaleModel;

        var column = ui.Column();
        var centered = new FrameLayout(activity);
        centered.AddView(column, new FrameLayout.LayoutParams(-1, -1, GravityFlags.CenterHorizontal));
        centered.LayoutChange += (_, e) =>
        {
            var width = e.Right - e.Left;
            if (width <= 0) return;
            var layout = (FrameLayout.LayoutParams)column.LayoutParameters!;
            var nextWidth = Math.Min(width, ui.Dp(620));
            if (layout.Width != nextWidth)
            {
                layout.Width = nextWidth;
                column.LayoutParameters = layout;
            }
        };
        RootView = centered;

        _header = ui.Row();
        _header.SetGravity(GravityFlags.CenterVertical);
        _header.SetPadding(ui.Dp(4), ui.Dp(8), ui.Dp(4), ui.Dp(16));
        column.AddView(_header, ui.FillWidth());

        _scroll = new ScrollView(activity) { FillViewport = true, VerticalScrollBarEnabled = false };
        _body = ui.Column();
        _body.FocusableInTouchMode = true;
        _body.SetPadding(0, 0, 0, ui.Dp(12));
        _scroll.AddView(_body, new FrameLayout.LayoutParams(-1, -2));
        column.AddView(_scroll, new LinearLayout.LayoutParams(-1, 0, 1));
    }

    public void Restore(string? route) => Show(Enum.TryParse<Destination>(route, out var parsed) && Enum.IsDefined(parsed)
        && (_host.Tailscale.Available || parsed is not (Destination.Network or Destination.Tailscale))
        ? parsed
        : Destination.Home);

    public bool GoBack()
    {
        if (!CanGoBack) return false;
        Show(ParentOf(Route));
        return true;
    }

    public void Refresh() => _refresh?.Invoke();

    public void HideKeyboard()
    {
        if (_body.FindFocus() is not EditText editor) return;
        (_activity.GetSystemService(Context.InputMethodService) as InputMethodManager)
            ?.HideSoftInputFromWindow(editor.WindowToken, HideSoftInputFlags.None);
        _body.RequestFocus();
    }

    private void Show(Destination route)
    {
        HideKeyboard();
        Route = route;
        _refresh = null;
        _header.RemoveAllViews();
        _body.RemoveAllViews();

        if (CanGoBack)
        {
            var back = _ui.ActionButton("‹", onClick: (_, _) => GoBack());
            back.ContentDescription = $"返回{TitleOf(ParentOf(route))}";
            back.SetTextSize(global::Android.Util.ComplexUnitType.Sp, 30);
            back.SetPadding(0, 0, 0, 0);
            _header.AddView(back, new LinearLayout.LayoutParams(_ui.Dp(44), _ui.Dp(44)) { RightMargin = _ui.Dp(12) });
        }
        var title = _ui.Label(TitleOf(route), route == Destination.Home ? 30 : 25, _ui.Colors.Ink, TypefaceStyle.Bold);
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
            title.AccessibilityHeading = true;
        _header.AddView(title);
        _header.SetMinimumHeight(_ui.Dp(76));

        switch (route)
        {
            case Destination.Home:
                var categories = new List<(Destination, string)>
                {
                    (Destination.Models, "模型提供商与 API 密钥"),
                    (Destination.Device, "系统权限、Shizuku 和 Linux 运行环境"),
                    (Destination.Data, "对话记录和专注数据库"),
                };
                if (_host.Tailscale.Available)
                    categories.Add((Destination.Network, "应用内 Tailscale 节点"));
                AddMenu([.. categories]);
                break;
            case Destination.Models:
                AddMenu(
                    (Destination.ModelConnection, "协议、服务端点与模型 ID"),
                    (Destination.Credentials, "管理本机保存的密钥"));
                break;
            case Destination.Device:
                AddMenu(
                    (Destination.AndroidPermissions, "使用情况、通知、悬浮窗与精确闹钟"),
                    (Destination.Shizuku, "服务连接和应用授权"),
                    (Destination.Sandbox, "安装状态与项目工作区"));
                break;
            case Destination.Data:
                AddMenu(
                    (Destination.History, "查看或打开保存在这台设备的会话"),
                    (Destination.WellbeingBackup, "生成专注数据库的 SQLite 快照"));
                break;
            case Destination.ModelConnection:
                _body.AddView(_modelForm, _ui.FillWidth());
                break;
            case Destination.Credentials:
                _body.AddView(_credentialForm(), _ui.FillWidth());
                break;
            case Destination.AndroidPermissions:
                BuildPermissions();
                break;
            case Destination.Shizuku:
                BuildShizuku();
                break;
            case Destination.Sandbox:
                BuildSandbox();
                break;
            case Destination.History:
                BuildHistory();
                break;
            case Destination.WellbeingBackup:
                BuildBackup();
                break;
            case Destination.Network:
                AddMenu((Destination.Tailscale, "连接节点并查看本机 Tailnet 地址"));
                break;
            case Destination.Tailscale:
                BuildTailscale();
                break;
        }

        _scroll.ScrollTo(0, 0);
        _onRouteChanged();
        Refresh();
    }

    private void AddMenu(params (Destination Route, string Description)[] entries)
    {
        var panel = _ui.Column();
        panel.Background = _ui.Pill(_ui.Colors.Surface, 22, _ui.Colors.Hairline);
        panel.ClipToOutline = true;

        foreach (var entry in entries)
        {
            if (panel.ChildCount != 0)
            {
                var divider = new View(_activity);
                divider.SetBackgroundColor(_ui.Colors.Hairline);
                panel.AddView(divider, new LinearLayout.LayoutParams(-1, 1)
                    { LeftMargin = _ui.Dp(16), RightMargin = _ui.Dp(16) });
            }

            var row = _ui.Row();
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(_ui.Dp(16), _ui.Dp(15), _ui.Dp(16), _ui.Dp(15));
            row.SetMinimumHeight(_ui.Dp(68));
            row.Focusable = true;
            row.Background = new RippleDrawable(ColorStateList.ValueOf(_ui.Colors.AccentSoft),
                null, new ColorDrawable(Color.White));
            row.ContentDescription = $"{TitleOf(entry.Route)}，{entry.Description}";
            row.Click += (_, _) => Show(entry.Route);

            var text = _ui.Column();
            text.ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
            text.AddView(_ui.Label(TitleOf(entry.Route), 16, _ui.Colors.Ink, TypefaceStyle.Bold), _ui.FillWidth(0, 3));
            text.AddView(_ui.Label(entry.Description, 13, _ui.Colors.Muted), _ui.FillWidth());
            row.AddView(text, new LinearLayout.LayoutParams(0, -2, 1));

            var chevron = _ui.Label("›", 24, _ui.Colors.Mint);
            chevron.ImportantForAccessibility = ImportantForAccessibility.No;
            row.AddView(chevron, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = _ui.Dp(12) });
            panel.AddView(row, _ui.FillWidth());
        }

        _body.AddView(panel, _ui.FillWidth());
    }

    private void BuildPermissions()
    {
        var card = _ui.Card();
        var buttons = new Button[Permissions.Length];
        for (var i = 0; i < Permissions.Length; i++)
        {
            var (key, title) = Permissions[i];
            var button = _ui.ActionButton(title, onClick: async (_, _) =>
            {
                try
                {
                    if (!await _host.Permissions.OpenCapabilitySettingsAsync(key))
                        Toast.MakeText(_activity, "无法打开系统权限设置。", ToastLength.Short)?.Show();
                }
                catch (Exception ex)
                {
                    Toast.MakeText(_activity, $"无法打开系统权限设置 · {ex.Message}", ToastLength.Short)?.Show();
                }
            });
            buttons[i] = button;
            card.AddView(button, _ui.FillWidth(0, 8));
        }

        card.AddView(_ui.Label("电池优化豁免可降低后台被系统限制的概率；系统询问时可以拒绝，拒绝后本应用仍可继续使用。",
            12.5f, _ui.Colors.Muted), _ui.FillWidth(0, 8));
        var battery = _ui.ActionButton("申请电池优化豁免", onClick: async (_, _) =>
        {
            try
            {
                if (!await _host.Permissions.OpenCapabilitySettingsAsync("batteryOptimization"))
                    Toast.MakeText(_activity, "无法打开电池优化设置。", ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                Toast.MakeText(_activity, $"无法打开电池优化设置 · {ex.Message}", ToastLength.Short)?.Show();
            }
            Refresh();
        });
        var batteryStatus = _ui.Label("", 13, _ui.Colors.Muted);
        card.AddView(battery, _ui.FillWidth(0, 6));
        card.AddView(batteryStatus, _ui.FillWidth());

        _refresh = () =>
        {
            for (var i = 0; i < buttons.Length; i++)
            {
                var (key, title) = Permissions[i];
                var status = _host.Permissions.IsCapabilityGranted(key) ? "已允许" : "未允许";
                buttons[i].Text = $"{title} · {status}";
            }
            var exempt = _host.Permissions.IsCapabilityGranted("batteryOptimization");
            batteryStatus.Text = exempt ? "电池优化 · 已豁免" : "电池优化 · 未豁免（可拒绝，拒绝不影响继续使用）";
            batteryStatus.SetTextColor(exempt ? _ui.Colors.Mint : _ui.Colors.Muted);
        };
        _body.AddView(card);
    }

    private void BuildShizuku()
    {
        var card = _ui.Card();
        var status = _ui.Label("读取 Shizuku 服务状态…", 14, _ui.Colors.Muted);
        var request = _ui.ActionButton("请求 Shizuku 授权", primary: true);
        var manager = _ui.ActionButton("打开 Shizuku 管理器");
        var refresh = _ui.ActionButton("刷新状态");
        var capsTitle = _ui.Label("本应用权限（点击「申请…」后由 Shizuku 弹窗确认，不会自动授权）", 13.5f, _ui.Colors.Ink, TypefaceStyle.Bold);
        var caps = _ui.Column();
        var outcome = _ui.Label("", 13, _ui.Colors.Muted);
        request.Enabled = false;
        refresh.Enabled = false;

        var rows = new Dictionary<string, (TextView Label, Button Apply, TextView Result)>(StringComparer.Ordinal);
        foreach (var (capability, title) in ShizukuCapabilities)
        {
            var row = _ui.Column();
            row.Background = _ui.Pill(_ui.Colors.SurfaceElevated, 14);
            row.SetPadding(_ui.Dp(12), _ui.Dp(10), _ui.Dp(12), _ui.Dp(10));
            var line = _ui.Row();
            line.SetGravity(GravityFlags.CenterVertical);
            var label = _ui.Label($"{title} · 读取中…", 13.5f, _ui.Colors.Ink, TypefaceStyle.Bold);
            line.AddView(label, new LinearLayout.LayoutParams(0, -2, 1));
            var apply = _ui.ActionButton($"申请{title}权限");
            apply.Visibility = ViewStates.Gone;
            apply.Enabled = false;
            line.AddView(apply, _ui.Wrap(0));
            row.AddView(line, _ui.FillWidth());
            var result = _ui.Label("", 12.5f, _ui.Colors.Muted);
            result.Visibility = ViewStates.Gone;
            row.AddView(result, _ui.FillWidth(4, 0));
            caps.AddView(row, _ui.FillWidth(0, 6));
            rows[capability] = (label, apply, result);
        }

        card.AddView(status, _ui.FillWidth(0, 12));
        card.AddView(request, _ui.FillWidth(0, 8));
        card.AddView(manager, _ui.FillWidth(0, 8));
        card.AddView(refresh, _ui.FillWidth(0, 12));
        card.AddView(capsTitle, _ui.FillWidth(0, 8));
        card.AddView(caps, _ui.FillWidth(0, 8));
        card.AddView(outcome, _ui.FillWidth());

        var busy = false;
        ShizukuSnapshot? last = null;

        bool IsCurrent() => Route == Destination.Shizuku && ReferenceEquals(card.Parent, _body)
            && !_activity.IsFinishing && !_activity.IsDestroyed;

        void UpdateButtons()
        {
            request.Enabled = !busy && last is not null && last.BinderAlive && last.PermissionGranted != true;
            refresh.Enabled = !busy;
            foreach (var (capability, _) in ShizukuCapabilities)
            {
                var (_, apply, _) = rows[capability];
                var permission = FindShizukuCapability(last, capability);
                var canApply = permission is { Supported: true, Granted: not true };
                apply.Visibility = canApply ? ViewStates.Visible : ViewStates.Gone;
                apply.Enabled = !busy && canApply;
            }
        }

        void Apply(ShizukuSnapshot snapshot)
        {
            last = snapshot;
            status.Text = FormatShizukuStatus(snapshot);
            foreach (var (capability, title) in ShizukuCapabilities)
            {
                var (label, _, _) = rows[capability];
                var permission = FindShizukuCapability(snapshot, capability);
                var granted = permission?.Granted;
                label.Text = permission is null
                    ? $"{title} · 状态未知"
                    : !permission.Supported
                        ? $"{title} · 当前系统不支持"
                        : granted == true
                            ? $"{title} · 已授权"
                            : snapshot.State == "ready"
                                ? $"{title} · 未授权"
                                : $"{title} · 未授权（需先完成 Shizuku 授权）";
                label.SetTextColor(granted == true ? _ui.Colors.Mint : _ui.Colors.Ink);
            }
            UpdateButtons();
        }

        async Task LoadAsync()
        {
            if (busy) return;
            busy = true;
            UpdateButtons();
            try
            {
                var snapshot = await _host.Shizuku.GetStatusAsync();
                if (!IsCurrent()) return;
                Apply(snapshot);
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                status.Text = $"状态读取失败 · {ex.Message}";
            }
            finally
            {
                busy = false;
                if (IsCurrent()) UpdateButtons();
            }
        }

        request.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            outcome.Text = "";
            UpdateButtons();
            try
            {
                var snapshot = await _host.Shizuku.RequestPermissionAsync(_activity, CancellationToken.None);
                if (!IsCurrent()) return;
                Apply(snapshot);
                var message = snapshot.PermissionGranted == true
                    ? "Shizuku 授权已允许。"
                    : snapshot.State switch
                    {
                        "permissionRequired" => "尚未获得 Shizuku 授权，请检查管理器中的授权状态。",
                        "unsupported" => "当前 Shizuku 服务版本不受支持。",
                        "notInstalled" => "未安装 Shizuku 管理器。",
                        "notRunning" => "未检测到运行中的 Shizuku 服务。",
                        "error" => "Shizuku 服务状态异常。",
                        _ => "尚未检测到可用的 Shizuku 授权。",
                    };
                outcome.Text = message;
                outcome.SetTextColor(_ui.Colors.Muted);
                Toast.MakeText(_activity, message, ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                outcome.Text = $"请求 Shizuku 授权失败 · {DescribeGrantOutcome(ex.Message)}";
                outcome.SetTextColor(_ui.Colors.DangerText);
            }
            finally
            {
                busy = false;
                if (IsCurrent()) UpdateButtons();
            }
        };

        refresh.Click += async (_, _) =>
        {
            outcome.Text = "";
            await LoadAsync();
        };

        manager.Click += async (_, _) =>
        {
            try
            {
                if (!await _host.Permissions.OpenCapabilitySettingsAsync("shizuku") && IsCurrent())
                    Toast.MakeText(_activity, "无法打开 Shizuku 管理器。", ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                outcome.Text = $"无法打开 Shizuku 管理器 · {ex.Message}";
                outcome.SetTextColor(_ui.Colors.DangerText);
            }
        };

        foreach (var (capability, title) in ShizukuCapabilities)
        {
            var (_, apply, result) = rows[capability];
            apply.Click += async (_, _) =>
            {
                if (busy) return;
                busy = true;
                result.Visibility = ViewStates.Visible;
                result.Text = $"正在申请{title}…";
                result.SetTextColor(_ui.Colors.Muted);
                UpdateButtons();
                try
                {
                    var code = await _host.Shizuku.GrantSelfCapabilityAsync(_activity, capability, CancellationToken.None);
                    if (!IsCurrent()) return;
                    result.Text = $"申请{title}结果：{DescribeGrantOutcome(code)}";
                    result.SetTextColor(code is "granted" or "alreadyGranted" ? _ui.Colors.Mint : _ui.Colors.DangerText);
                    try
                    {
                        var snapshot = await _host.Shizuku.GetStatusAsync();
                        if (!IsCurrent()) return;
                        Apply(snapshot);
                    }
                    catch (Exception ex)
                    {
                        if (!IsCurrent()) return;
                        status.Text = $"状态刷新失败 · {ex.Message}";
                    }
                }
                catch (Exception ex)
                {
                    if (!IsCurrent()) return;
                    result.Text = $"申请{title}失败 · {ex.Message}";
                    result.SetTextColor(_ui.Colors.DangerText);
                }
                finally
                {
                    busy = false;
                    if (IsCurrent()) UpdateButtons();
                }
            };
        }

        _refresh = () => { _ = LoadAsync(); };
        _body.AddView(card);
    }

    private static ShizukuPermission? FindShizukuCapability(ShizukuSnapshot? snapshot, string capability)
    {
        if (snapshot is null || !snapshot.Permissions.TryGetValue(capability, out var permission))
            return null;
        return permission;
    }

    private static string FormatShizukuStatus(ShizukuSnapshot snapshot)
    {
        if (!snapshot.ManagerInstalled && !snapshot.BinderAlive) return "未安装 Shizuku 管理器。";
        if (!snapshot.BinderAlive)
            return string.IsNullOrWhiteSpace(snapshot.Error) ? "Shizuku 服务尚未连接。" : $"Shizuku 服务尚未连接 · {snapshot.Error}";
        var permission = snapshot.PermissionGranted switch { true => "已授权", false => "未授权", _ => "授权状态未知" };
        var error = string.IsNullOrWhiteSpace(snapshot.Error) ? "" : $" · {snapshot.Error}";
        return $"服务已连接 · {permission} · {snapshot.State}{error}";
    }

    private static string DescribeGrantOutcome(string code) => code switch
    {
        "" => "未返回结果",
        "granted" => "已授权",
        "alreadyGranted" => "此前已授权",
        "unconfirmed" => "已执行但尚未确认生效，请在系统设置中核对",
        "unsupported" => "当前系统或 Shizuku 版本不支持",
        "invalid_argument" => "权限项无效",
        "cancelled" => "已取消申请",
        "unavailable" => "Shizuku 服务暂不可用",
        "busy" => "Shizuku 正忙，请稍后再试",
        "timeout" => "等待 Shizuku 确认超时",
        "permissionRequired" => "需先完成 Shizuku 授权",
        "notRunning" => "Shizuku 服务未运行",
        "notInstalled" => "未安装 Shizuku 管理器",
        "rejected" => "调用身份校验未通过",
        "failed" => "执行失败",
        _ => code,
    };

    private void BuildSandbox()
    {
        var card = _ui.Card();
        var status = _ui.Label("", 14, _ui.Colors.Muted);
        card.AddView(status, _ui.FillWidth(0, 8));
        card.AddView(_ui.Label("在工作台的「本机沙盒」管理运行时和执行命令。", 13, _ui.Colors.Muted), _ui.FillWidth());
        _refresh = () =>
        {
            var snapshot = _host.SandboxManager.GetStatus();
            status.Text = snapshot.State == "ready" ? $"运行时可用 · {snapshot.RuntimeVersion}" : "运行时尚未就绪。";
        };
        _body.AddView(card);
    }

    private void BuildHistory()
    {
        var card = _ui.Card();
        var status = _ui.Label("读取本机会话列表…", 14, _ui.Colors.Muted);
        var open = _ui.ActionButton("打开会话列表", primary: true, onClick: (_, _) => _showHistory());
        open.Enabled = false;
        card.AddView(status, _ui.FillWidth(0, 10));
        card.AddView(open, _ui.FillWidth());
        _body.AddView(card);

        var loading = false;
        bool IsCurrent() => Route == Destination.History && ReferenceEquals(card.Parent, _body)
            && !_activity.IsFinishing && !_activity.IsDestroyed;

        async Task RefreshAsync()
        {
            if (loading) return;
            loading = true;
            open.Enabled = false;
            try
            {
                var sessions = await Task.Run(() => _host.SessionStore.ListSessions());
                if (!IsCurrent()) return;
                var count = sessions.Count;
                var damaged = sessions.Count(static s => !string.IsNullOrWhiteSpace(s.Error));
                status.Text = count == 0
                    ? "暂无本地历史会话。"
                    : damaged > 0
                        ? $"本机保存了 {count} 个会话，其中 {damaged} 个日志损坏或无法读取；仍可打开列表查看。"
                        : $"本机保存了 {count} 个会话。";
                status.SetTextColor(damaged > 0 ? _ui.Colors.DangerText : _ui.Colors.Muted);
                open.Enabled = count > 0;
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                status.Text = $"读取历史会话失败 · {ex.Message}";
                status.SetTextColor(_ui.Colors.DangerText);
            }
            finally
            {
                loading = false;
            }
        }

        _refresh = () => { _ = RefreshAsync(); };
    }

    private void BuildBackup()
    {
        var card = _ui.Card();
        var status = _ui.Label("备份包含专注和应用限制的数据库记录，保存在 FuFuJiii 的私有目录。", 14, _ui.Colors.Muted);
        var backup = _ui.ActionButton("创建本机备份", primary: true);
        card.AddView(status, _ui.FillWidth(0, 10));
        card.AddView(backup, _ui.FillWidth());
        _body.AddView(card);

        var busy = false;
        bool IsCurrent() => Route == Destination.WellbeingBackup && ReferenceEquals(card.Parent, _body)
            && !_activity.IsFinishing && !_activity.IsDestroyed;

        backup.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            backup.Enabled = false;
            status.Text = "正在创建本机备份…";
            status.SetTextColor(_ui.Colors.Muted);
            try
            {
                var path = await Task.Run(() => _host.WellbeingDatabase.ExportSnapshotBackup());
                if (!IsCurrent()) return;
                status.Text = $"已创建本机备份\n{System.IO.Path.GetFileName(path)}";
                status.SetTextColor(_ui.Colors.Mint);
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                status.Text = $"备份失败 · {ex.Message}";
                status.SetTextColor(_ui.Colors.DangerText);
            }
            finally
            {
                busy = false;
                if (IsCurrent()) backup.Enabled = true;
            }
        };
    }

    private void BuildTailscale()
    {
        var card = _ui.Card();
        var status = _ui.Label("读取节点状态…", 14, _ui.Colors.Muted);
        var key = _ui.InputBox("授权密钥（可选）",
            inputType: InputTypes.ClassText | InputTypes.TextVariationPassword);
        key.ImportantForAutofill = ImportantForAutofill.No;
        var start = _ui.ActionButton("启动节点", primary: true);
        var login = _ui.ActionButton("在浏览器中授权");
        var stop = _ui.ActionButton("停止节点");
        var refresh = _ui.ActionButton("刷新状态");
        Uri? loginUri = null;
        var busy = false;
        start.Enabled = login.Enabled = stop.Enabled = false;

        async Task UpdateAsync(Func<Task<TailscaleStatus>> operation)
        {
            if (busy) return;
            busy = true;
            start.Enabled = stop.Enabled = login.Enabled = refresh.Enabled = false;
            try
            {
                var snapshot = await operation();
                loginUri = snapshot.LoginUri;
                status.Text = snapshot.State switch
                {
                    "Off" => "Tailscale 已关闭。",
                    "Running" => $"已连接\n{string.Join('\n', new[] { snapshot.DnsName }.Concat(snapshot.Addresses).Where(s => !string.IsNullOrEmpty(s)))}",
                    "NeedsLogin" when loginUri is null => "节点需要登录。请点「刷新状态」获取授权入口。",
                    "NeedsLogin" => "节点需要登录。点「在浏览器中授权」，完成后返回此页刷新状态。",
                    "NeedsMachineAuth" => "等待 Tailnet 管理员批准此节点。",
                    _ => $"节点状态 · {snapshot.State}",
                };
                start.Enabled = snapshot.State == "Off";
                stop.Enabled = snapshot.State != "Off";
                login.Enabled = loginUri is not null;
                key.Enabled = start.Enabled;
            }
            catch (Exception)
            {
                status.Text = "无法读取或更新节点状态。请尝试刷新或停止节点。";
                start.Enabled = stop.Enabled = key.Enabled = true;
            }
            finally
            {
                busy = false;
                refresh.Enabled = true;
            }
        }

        start.Click += async (_, _) =>
        {
            var authKey = key.Text?.Trim() ?? "";
            key.Text = "";
            HideKeyboard();
            await UpdateAsync(() => _host.Tailscale.StartAsync(authKey));
        };
        stop.Click += async (_, _) =>
        {
            if (!await _disconnectTailscaleModel())
            {
                status.Text = "请先结束当前对话回合或等模型配置完成。";
                return;
            }
            await UpdateAsync(_host.Tailscale.StopAsync);
        };
        login.Click += (_, _) =>
        {
            if (loginUri is null) return;
            try
            {
                using var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(loginUri.AbsoluteUri));
                _activity.StartActivity(intent);
            }
            catch (ActivityNotFoundException)
            {
                status.Text = "未找到可打开授权页面的浏览器。";
            }
        };
        refresh.Click += async (_, _) => await UpdateAsync(_host.Tailscale.ReadAsync);
        _refresh = () => _ = UpdateAsync(_host.Tailscale.ReadAsync);
        card.AddView(status, _ui.FillWidth(0, 10));
        card.AddView(_ui.Label("模型连接可选择这条网络。沙盒沿用当前网络。", 13, _ui.Colors.Muted), _ui.FillWidth(0, 12));
        card.AddView(key, _ui.FillWidth(0, 8));
        foreach (var button in new[] { start, login, refresh, stop })
            card.AddView(button, _ui.FillWidth(0, 6));
        _body.AddView(card);
    }

    private static Destination ParentOf(Destination route) => route switch
    {
        Destination.ModelConnection or Destination.Credentials => Destination.Models,
        Destination.AndroidPermissions or Destination.Shizuku or Destination.Sandbox => Destination.Device,
        Destination.History or Destination.WellbeingBackup => Destination.Data,
        Destination.Tailscale => Destination.Network,
        _ => Destination.Home,
    };

    private static string TitleOf(Destination route) => route switch
    {
        Destination.Home => "设置",
        Destination.Models => "模型与凭据",
        Destination.ModelConnection => "模型连接",
        Destination.Credentials => "密钥管理",
        Destination.Device => "设备与运行环境",
        Destination.AndroidPermissions => "Android 权限",
        Destination.Shizuku => "Shizuku",
        Destination.Sandbox => "Linux 沙盒",
        Destination.Data => "本机数据",
        Destination.History => "历史会话",
        Destination.WellbeingBackup => "专注数据库备份",
        Destination.Network => "网络",
        Destination.Tailscale => "Tailscale",
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };
}
