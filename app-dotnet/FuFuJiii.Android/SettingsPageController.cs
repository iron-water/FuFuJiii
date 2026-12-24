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

    private readonly Activity _activity;
    private readonly UiKit _ui;
    private readonly AndroidAppHost _host;
    private readonly View _modelForm;
    private readonly Func<View> _credentialForm;
    private readonly Action _showHistory;
    private readonly Action _onRouteChanged;
    private readonly Func<bool> _disconnectTailscaleModel;
    private readonly LinearLayout _header;
    private readonly ScrollView _scroll;
    private readonly LinearLayout _body;
    private Action? _refresh;

    public View RootView { get; }
    public Destination Route { get; private set; }
    public bool CanGoBack => Route != Destination.Home;

    public SettingsPageController(Activity activity, UiKit ui, AndroidAppHost host, View modelForm,
        Func<View> credentialForm, Action showHistory, Action onRouteChanged, Func<bool> disconnectTailscaleModel)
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
                    (Destination.Sandbox, "安装状态与会话工作区"));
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
                if (!await _host.Permissions.OpenCapabilitySettingsAsync(key))
                    Toast.MakeText(_activity, "无法打开系统权限设置。", ToastLength.Short)?.Show();
            });
            buttons[i] = button;
            card.AddView(button, _ui.FillWidth(0, 8));
        }
        _refresh = () =>
        {
            for (var i = 0; i < buttons.Length; i++)
            {
                var (key, title) = Permissions[i];
                var status = _host.Permissions.IsCapabilityGranted(key) ? "已允许" : "未允许";
                buttons[i].Text = $"{title} · {status}";
            }
        };
        _body.AddView(card);
    }

    private void BuildShizuku()
    {
        var card = _ui.Card();
        var status = _ui.Label("读取 Shizuku 服务状态…", 14, _ui.Colors.Muted);
        var request = _ui.ActionButton("请求 Shizuku 授权", primary: true, onClick: async (_, _) =>
        {
            var requested = await Task.Run(() => _host.Shizuku.RequestPermission());
            Toast.MakeText(_activity, requested ? "已请求授权，请查看系统提示。" : "无法请求授权，请检查 Shizuku 服务。",
                ToastLength.Short)?.Show();
            Refresh();
        });
        request.Enabled = false;
        card.AddView(status, _ui.FillWidth(0, 12));
        card.AddView(request, _ui.FillWidth(0, 8));
        card.AddView(_ui.ActionButton("打开 Shizuku 管理器", onClick: async (_, _) =>
        {
            if (!await _host.Permissions.OpenCapabilitySettingsAsync("shizuku"))
                Toast.MakeText(_activity, "无法打开 Shizuku 管理器。", ToastLength.Short)?.Show();
        }), _ui.FillWidth(0, 8));
        card.AddView(_ui.ActionButton("刷新状态", onClick: (_, _) => Refresh()), _ui.FillWidth());
        _refresh = async () =>
        {
            try
            {
                var snapshot = await _host.Shizuku.GetStatusAsync();
                if (Route != Destination.Shizuku || !ReferenceEquals(card.Parent, _body)) return;
                status.Text = FormatShizukuStatus(snapshot);
                request.Enabled = snapshot.BinderAlive && snapshot.PermissionGranted == false;
            }
            catch (Exception ex)
            {
                status.Text = $"状态读取失败 · {ex.Message}";
                request.Enabled = false;
            }
        };
        _body.AddView(card);
    }

    private static string FormatShizukuStatus(ShizukuSnapshot snapshot)
    {
        if (!snapshot.ManagerInstalled && !snapshot.BinderAlive) return "未安装 Shizuku 管理器。";
        if (!snapshot.BinderAlive) return "Shizuku 服务尚未连接。";
        var permission = snapshot.PermissionGranted switch { true => "已授权", false => "未授权", _ => "授权状态未知" };
        return $"服务已连接 · {permission}";
    }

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
        var status = _ui.Label("", 14, _ui.Colors.Muted);
        var open = _ui.ActionButton("打开会话列表", primary: true, onClick: (_, _) => _showHistory());
        card.AddView(status, _ui.FillWidth(0, 10));
        card.AddView(open, _ui.FillWidth());
        _refresh = () =>
        {
            var count = _host.SessionStore.ListSessions().Count;
            status.Text = count > 0 ? $"本机保存了 {count} 个会话。" : "暂无本地历史会话。";
            open.Enabled = count > 0;
        };
        _body.AddView(card);
    }

    private void BuildBackup()
    {
        var card = _ui.Card();
        var status = _ui.Label("备份包含专注和应用限制的数据库记录，保存在 FuFuJiii 的私有目录。", 14, _ui.Colors.Muted);
        card.AddView(status, _ui.FillWidth(0, 10));
        card.AddView(_ui.ActionButton("创建本机备份", primary: true, onClick: (_, _) =>
        {
            try
            {
                var path = _host.WellbeingDatabase.ExportSnapshotBackup();
                status.Text = $"已创建本机备份\n{System.IO.Path.GetFileName(path)}";
            }
            catch (Exception ex)
            {
                status.Text = $"备份失败 · {ex.Message}";
            }
        }), _ui.FillWidth());
        _body.AddView(card);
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
                    "NeedsLogin" => "等待 Tailscale 授权。授权完成后返回此页查看状态。",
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
            if (!_disconnectTailscaleModel())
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
