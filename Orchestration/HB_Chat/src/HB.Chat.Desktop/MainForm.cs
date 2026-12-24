using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;

namespace HB.Chat.Desktop;

/// <summary>
/// 큰 창: 위 탭 줄(채팅 · 대시보드) + WebView2 둘(같은 사용자 데이터 폴더). 켤 때 두 서버를 띄우거나 붙는다.
/// 5차 b: Windows 제목 줄 없이 앱이 맨 위 줄(<see cref="TitleBar"/>)을 그리고, 채팅 서버의 화면 테마를 창 틀 · WebView2 색 설정에 입힌다.
/// WebView2 규칙: 호스트 다리 없음(웹 메시지 · 호스트 객체 끔), 권한 요청 모두 거부, WebRTC를 문서 생성 스크립트로 지움(위젯 · 중첩 틀까지 — 0번 실측),
/// localhost 말고 이름 조회를 막음(DNS로 알리는 길 — dns-prefetch 등), 큰 틀 이동 · 새 창은 <see cref="NavigationPolicy"/>와 사용자 클릭,
/// 하위 틀은 about:srcdoc · about:blank만, 사용자 프로토콜 실행 거부. 화면은 HTTP 응답으로만 띄운다 (페이지 CSP가 붙게).
/// </summary>
public sealed class MainForm : Form
{
    /// <summary>
    /// 위젯이 WebRTC(STUN · TURN 주소로 DNS · UDP)로 글을 내보내지 못하게 생성자를 지우고 다시 정의하지 못하게 한다.
    /// 문서 생성 스크립트는 모든 틀(위젯 srcdoc · 위젯이 만든 안쪽 iframe)에서 돈다 — 0번 실측. 브라우저 인자(--force-webrtc-ip-handling-policy)는 막지 못했다.
    /// 채팅 · 대시보드 화면은 WebRTC를 쓰지 않는다.
    /// </summary>
    internal const string WebRtcBlock =
        "(()=>{for(const k of ['RTCPeerConnection','webkitRTCPeerConnection','RTCDataChannel','RTCIceCandidate','RTCSessionDescription','RTCRtpSender','RTCRtpReceiver'])" +
        "{try{delete window[k];}catch(e){}try{Object.defineProperty(window,k,{value:undefined,configurable:false,writable:false});}catch(e){}}})();";

    /// <summary>
    /// 이 창의 WebView2는 localhost만 쓴다 (밖 주소는 기본 브라우저로). 그 밖의 이름 조회를 모두 실패시켜 dns-prefetch · preconnect ·
    /// STUN 이름처럼 CSP가 다루지 않는 DNS 길을 막는다.
    /// </summary>
    internal const string BrowserArguments = "--host-resolver-rules=\"MAP * ~NOTFOUND , EXCLUDE localhost\"";

    private readonly DesktopSettings _settings;
    private readonly string? _startWarning;
    private readonly EventWaitHandle _show, _exitSignal;
    private RegisteredWaitHandle? _showWait, _exitWait;
    private readonly Uri _chatUrl, _dashboardUrl;
    private readonly NavigationPolicy _policy;

    /// <summary>
    /// 맨 위 줄 (5차 b — Windows 제목 줄 대신): 탭 채팅 · 대시보드 · 앱 · 설정. 설정(3차 d)은 채팅 탭에서 /Settings를 여는 바로 가기.
    /// </summary>
    private readonly TitleBar _titleBar = new("HB Chat",
        [("채팅", null), ("대시보드", null), ("앱", "Claude · ChatGPT · Gemini 웹 (따로 된 로그인)"), ("설정", "작업 폴더 · 방 이름 · 화면 테마 (채팅 탭에서 열림)")]);
    private const int ChatTabIndex = 0, DashTabIndex = 1, AppsTabIndex = 2, SettingsTabIndex = 3;
    private readonly Panel _body = new() { Dock = DockStyle.Fill };
    private readonly WebView2 _chatView = new() { Dock = DockStyle.Fill };
    private readonly WebView2 _dashView = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly AppsPane _apps;
    private bool _appsShown;
    /// <summary>화면 대신 보이는 안내 (서버 준비 중 · 오류) + 서버가 멈춰 있으면 "다시 켜기" 단추.</summary>
    private readonly TableLayoutPanel _notice = new() { Dock = DockStyle.Fill, Visible = false, ColumnCount = 1, RowCount = 3, Padding = new Padding(24) };
    private readonly Label _message = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomCenter };
    private readonly Button _restart = new()
    {
        Text = "다시 켜기", AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.None, FlatStyle = FlatStyle.Flat,
        Padding = new Padding(12, 4, 12, 4), Margin = new Padding(3, 14, 3, 3),
    };
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly CancellationTokenSource _cts = new();
    private readonly string _placementPath;
    private readonly Lock _traceGate = new();
    private DesktopJob? _job;
    private ServerKeeper? _chatServer, _dashServer;
    private AppTab _tab = AppTab.Chat;
    /// <summary>서버 정보를 만들기 전 · 못 만든 까닭 (저장소 못 찾음 · WebView2 없음). 만든 뒤에는 null — 그때부터 서버마다의 오류를 본다.</summary>
    private string? _startError = "서버 준비 중…";
    private string? ChatError => _startError ?? _chatServer?.Error;
    private string? DashError => _startError ?? _dashServer?.Error;
    /// <summary>서버가 준비되면 열 주소. 없으면 화면을 건드리지 않는다.</summary>
    private string? _dashPending, _chatPending;
    /// <summary>마지막 이동이 실패한 화면 — 서버가 돌아오면 이것만 다시 연다.</summary>
    private readonly HashSet<WebView2> _failedViews = [];
    private volatile bool _closing;

    // 트레이 · 알림 (2-3 b)
    private readonly TrayIcons _trayIcons = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _trayMenu = new();
    private RoomWatcher? _watcher;
    private Dictionary<string, RoomState>? _rooms;
    private readonly FailureMarks _unseenFailures = new();
    private string? _balloonRoom;
    private bool _exiting, _confirming;

    // 미니 창 · 단축키 (2-3 c)
    private CoreWebView2Environment? _env;
    private MiniForm? _mini;
    private Task? _miniReady;
    private IReadOnlyList<RoomState> _roomList = [];
    private bool _hotkeyRegistered;

    // 바탕화면 펫
    private PetController? _pet;
    private readonly ToolStripMenuItem _petItem = new("펫 보이기");
    private const int HotkeyId = 0x4842, WmHotkey = 0x0312;

    /// <param name="args">앱이 받은 인자 — "다시 빌드하고 켜기"가 같은 인자로 다시 켠다.</param>
    public MainForm(DesktopSettings settings, string? startWarning, EventWaitHandle show, EventWaitHandle exit, IReadOnlyList<string> args)
    {
        _settings = settings;
        _startWarning = startWarning;
        _show = show;
        _exitSignal = exit;
        _chatUrl = new Uri(settings.ChatUrl); // DesktopSettings.Load가 루프백 http만 남긴다
        _dashboardUrl = new Uri(settings.DashboardUrl);
        _policy = new NavigationPolicy(_chatUrl, _dashboardUrl);
        _placementPath = Path.Combine(settings.DataFolder, "desktop-window.json");
        _themePath = Path.Combine(settings.DataFolder, "desktop-theme.json");
        _theme = Appearance.LoadLast(_themePath) ?? Appearance.Default;
        _apps = new AppsPane(settings.DataFolder, Trace) { Dock = DockStyle.Fill, Visible = false };

        Text = "HB Chat";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); // exe 아이콘(app.ico) — 작업 표시줄 · Alt+Tab
        MinimumSize = WindowPlacement.MinSize;
        Size = new Size(1280, 860);
        StartPosition = FormStartPosition.CenterScreen;
        if (WindowPlacement.Load(_placementPath)?.FitTo(Screen.AllScreens.Select(s => s.WorkingArea)) is { } p)
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = p.Bounds;
            if (p.Maximized) WindowState = FormWindowState.Maximized;
        }

        _titleBar.TabClicked += tab =>
        {
            switch (tab)
            {
                // 설정 화면에서 '채팅'을 누르면 방 목록으로 돌아간다 (4차 B1 — 설정은 채팅 탭 안의 화면)
                case ChatTabIndex: ShowTab(AppTab.Chat, OnSettingsPage ? _chatUrl.AbsoluteUri : null); break;
                case DashTabIndex: ShowTab(AppTab.Dashboard, null); break;
                case AppsTabIndex: ShowTab(AppTab.Apps, null); break;
                case SettingsTabIndex: ShowTab(AppTab.Chat, new Uri(_chatUrl, "/Settings").AbsoluteUri); break;
            }
        };
        _titleBar.MinimizeClicked += () => WindowState = FormWindowState.Minimized;
        _titleBar.MaximizeClicked += () => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
        _titleBar.CloseClicked += Close; // 닫기(X)와 같다 — 트레이로 숨김
        _titleBar.RequiredWidthChanged += UpdateMinimumSize;
        _notice.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _notice.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _notice.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _notice.Controls.Add(_message, 0, 0);
        _notice.Controls.Add(_restart, 0, 1);
        _restart.FlatAppearance.BorderSize = 0;
        _restart.Click += (_, _) => _ = (_tab == AppTab.Chat ? _chatServer : _dashServer)?.RestartAsync();
        _body.Controls.AddRange([_chatView, _dashView, _apps, _notice]);
        Controls.Add(_body);
        Controls.Add(_titleBar);
        UpdateTabs();
        ApplyTheme(_theme);
        // 시스템 따름일 때 Windows 밝게 · 어둡게를 바꾸면 맨 위 줄도 따라간다 (웹 화면은 WebView2가 따라감)
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        // 토스트 누르기 — 될수록 일찍 구독한다 (앱이 꺼진 채 알림 센터에서 눌러 켜진 경우도 이 이벤트로 온다)
        ToastNotificationManagerCompat.OnActivated += OnToastActivated;

        // 트레이 (2-3 b): 닫기(X)는 여기로 숨김, 메뉴 열기 · 끝내기, 두 번 누르면 열기, 풍선을 누르면 그 방
        _trayMenu.Items.Add("열기", null, (_, _) => BringUp());
        _trayMenu.Items.Add("미니 창", null, (_, _) => ToggleMini());
        _trayMenu.Items.Add(_petItem);
        _petItem.Click += (_, _) => _pet?.SetVisible(!_pet.Visible);
        _trayMenu.Items.Add(new ToolStripSeparator());
        var layout = RepoLayout.Find(AppContext.BaseDirectory);
        var batch = RebuildCommand.Batch(layout);
        if (layout is not null) _update = new RepoUpdate(layout);
        _updatedFrom = RebuildCommand.UpdatedFrom(args);
        _trayMenu.Items.Add(new ToolStripMenuItem("새 판 받고 다시 켜기", null, (_, _) => UpdateAndRebuild(batch!, args)) { Enabled = batch is not null });
        _trayMenu.Items.Add(new ToolStripMenuItem("다시 빌드하고 켜기", null, (_, _) =>
        {
            if (!_updating && !_confirming) Rebuild(batch!, args); // 새 판을 받는 중에 배치를 띄우면 도는 배치 파일이 바뀐다
        }) { Enabled = batch is not null });
        _trayMenu.Items.Add("끝내기", null, (_, _) => Exit());
        _tray = new NotifyIcon { Icon = _trayIcons[TrayLevel.Idle], Text = "HB Chat", ContextMenuStrip = _trayMenu, Visible = true };
        _tray.DoubleClick += (_, _) => BringUp();
        _tray.BalloonTipClicked += (_, _) => OpenRoom(_balloonRoom);
        // 작업 표시줄 · Alt-Tab으로 앞에 오면 보고 있는 방의 안 본 실패를 지운다
        Activated += (_, _) => UpdateTray();
        Deactivate += (_, _) => ViewingChanged();

        // 바탕화면 펫 (결정 "기본 켬"): 누르면 그 방 미니 창을 펫 옆에, 오른쪽 메뉴 "미니 창"은 미니 창 토글
        _pet = new PetController(settings.DataFolder, _chatUrl, _http, Trace);
        _pet.Clicked += (roomId, near) => ToggleMini(roomId, near);
        _pet.MiniRequested += () => ToggleMini();
        _pet.VisibleChanged += visible => _petItem.Checked = visible;
        _petItem.Checked = _pet.Visible;
        _pet.Start(Appearance.IsDark(_theme, Appearance.SystemDark()));
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => OnShowSignal(BringUp), null, -1, false);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(_exitSignal, (_, _) => OnShowSignal(Exit), null, -1, false);
        if (_pendingToastRoom is { } toastRoom) // 창이 생기기 전에 누른 토스트
        {
            _pendingToastRoom = null;
            OpenRoom(toastRoom);
        }
        if (_startWarning is not null)
        {
            _warnings.Add(_startWarning); // 서버 상태가 써져도 남게 (C6)
            SetStatus("");
        }
        try
        {
            await StartAsync();
        }
        catch (OperationCanceledException)
        {
            // 켜는 중에 닫음 — 조용히 끝낸다 (지휘자 검토 R2)
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or Win32Exception or IOException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (_closing) return;
            _startError = "켜지 못했습니다: " + ex.Message;
            UpdateTabs();
        }
        await TellUpdatedAsync();
    }

    private async Task StartAsync()
    {
        var layout = RepoLayout.Find(AppContext.BaseDirectory);
        if (layout is null && (_settings.ChatServerExe is null || _settings.DashboardServerExe is null))
        {
            _startError = "저장소의 HB_Chat 폴더를 찾지 못했습니다 — desktop.json에 ChatServerExe · DashboardServerExe를 적으세요.";
            UpdateTabs();
            return;
        }
        _job = new DesktopJob();
        var chatExe = _settings.ChatServerExe ?? layout!.ChatServerExe;
        var dashExe = _settings.DashboardServerExe ?? layout!.DashboardServerExe;
        var chat = new LocalServer(ServerKind.Chat, _chatUrl, chatExe, layout?.ChatProjectDir ?? Path.GetDirectoryName(chatExe)!, [],
            Path.Combine(_settings.LogFolder, "desktop-chat-server.log"));
        var publish = _settings.PublishDir ?? layout?.PublishDir();
        var dash = new LocalServer(ServerKind.Dashboard, _dashboardUrl, dashExe, layout?.DashboardProjectDir ?? Path.GetDirectoryName(dashExe)!,
            publish is null ? [] : ["--Dashboard:McpConfigDir=" + publish], Path.Combine(_settings.LogFolder, "desktop-dashboard-server.log"));

        var arguments = BrowserArguments + (_settings.DebugPort is { } port ? $" --remote-debugging-port={port}" : "");
        var env = _env = await CoreWebView2Environment.CreateAsync(null, _settings.WebViewFolder, new CoreWebView2EnvironmentOptions(arguments));
        await ConfigureAsync(_chatView, AppTab.Chat, env);
        await ConfigureAsync(_dashView, AppTab.Dashboard, env);
        // 테마는 설정 화면에서 저장(폼 POST → 다시 열기)할 때 바뀐다 — 채팅 화면이 새로 열릴 때마다 다시 읽는다 (5차 b)
        _chatView.CoreWebView2.NavigationCompleted += (_, _) => RefreshAppearance();
        TrackFailure(_chatView);
        TrackFailure(_dashView);

        // 서버마다 따로 기다린다 — 한쪽이 늦거나 실패해도 다른 탭은 준비되는 대로 연다. 그 뒤로도 지켜보다 꺼지면 다시 켠다
        var progress = new Progress<string>(SetStatus);
        _chatPending ??= _chatUrl.AbsoluteUri;
        _dashPending ??= _dashboardUrl.AbsoluteUri;
        _chatServer = new ServerKeeper(chat, _job, _http, progress, Trace, _cts.Token);
        _dashServer = new ServerKeeper(dash, _job, _http, progress, Trace, _cts.Token);
        _startError = null;
        _chatServer.Changed += OnServerChanged;
        _dashServer.Changed += OnServerChanged;
        _chatServer.Ready += OnChatReady;
        _dashServer.Ready += _ =>
        {
            Reopen(_dashView, _dashPending);
            _dashPending = null;
        };
        await Task.WhenAll(_chatServer.StartAsync(), _dashServer.StartAsync());
    }

    private void OnServerChanged()
    {
        UpdateTabs();
        // 처음에는 둘 다 정해진 뒤에 — 켜는 동안에는 "늦게 뜹니다" 같은 진행 글이 이 줄을 쓴다
        ShowServerStatus();
    }

    private void ShowServerStatus()
    {
        if (_chatServer is { State: not KeeperState.Starting } chat && _dashServer is { State: not KeeperState.Starting } dash)
            SetStatus(string.Join(" · ", Describe(chat), Describe(dash)));
    }

    private void OnChatReady(bool restarted)
    {
        Reopen(_chatView, _chatPending);
        _chatPending = null;
        if (_mini is { } mini) Reopen(mini.View, null);
        // 듣기는 앱에서 하나만 — 서버를 다시 켜도 스스로 다시 붙는다
        if (_watcher is null)
        {
            _watcher = new RoomWatcher(_chatUrl, OnRooms, OnConnection, SynchronizationContext.Current!, OnLimitAlerts);
            _watcher.Start();
        }
        if (restarted) Announce(new PetSaying(NoticeKind.Failed, "서버 다시 켬", "서버가 꺼져 다시 켰습니다", "돌던 턴은 멈췄습니다."), "server");
    }

    /// <summary>
    /// 서버가 준비됨: 열 주소가 있으면 열고, 없으면 마지막 이동이 실패한 화면만 다시 연다. 그 밖에는 새로 고치지 않는다 —
    /// 화면은 스스로 다시 붙고, 새로 고치면 입력칸에 쓰던 글이 사라진다.
    /// </summary>
    private void Reopen(WebView2 view, string? pending)
    {
        try
        {
            if (pending is not null) view.CoreWebView2.Navigate(pending);
            else if (_failedViews.Contains(view)) view.CoreWebView2.Navigate(view.CoreWebView2.Source);
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ArgumentException)
        {
            Trace("화면을 다시 열지 못함: " + ex.Message); // 화면 엔진이 끝난 경우 — ProcessFailed가 안내한다
        }
    }

    private void TrackFailure(WebView2 view)
    {
        view.CoreWebView2.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess || e.HttpStatusCode != 0) _failedViews.Remove(view); // 서버가 답했으면 오류 화면(404 등)이라도 실패가 아니다
            // 취소한 이동 · 내려받기는 앞 화면이 그대로 있다
            else if (e.WebErrorStatus is not (CoreWebView2WebErrorStatus.OperationCanceled or CoreWebView2WebErrorStatus.ConnectionAborted)) _failedViews.Add(view);
        };
    }

    /// <summary>상태 줄: "채팅 5290" (앱이 띄움) · "(붙음)" (이미 떠 있던 것) · "(다시 켜는 중)" · "(안 됨)" (오류 — 그 탭에 이유).</summary>
    private static string Describe(ServerKeeper k) =>
        $"{(k.Server.Kind == ServerKind.Chat ? "채팅" : "대시보드")} {k.Server.BaseUrl.Port}{k.State switch
        {
            KeeperState.Up => k.Server.Owned ? "" : " (붙음)",
            KeeperState.Restarting => " (다시 켜는 중)",
            _ => " (안 됨)",
        }}";

    private async Task ConfigureAsync(WebView2 view, AppTab tab, CoreWebView2Environment env)
    {
        await view.EnsureCoreWebView2Async(env);
        var core = view.CoreWebView2;
        var s = core.Settings;
        s.IsWebMessageEnabled = false;      // 페이지 · 위젯이 호스트에 말을 걸 길 없음 (알림은 호스트가 HTTP로 직접)
        s.AreHostObjectsAllowed = false;
        s.IsStatusBarEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.AreDevToolsEnabled = true;        // 개인 앱 — 문제 볼 때
        core.Profile.PreferredColorScheme = Appearance.Scheme(_theme); // 대시보드처럼 테마 설정이 없는 화면도 밝기를 따른다 (5차 b)
        await core.AddScriptToExecuteOnDocumentCreatedAsync(WebRtcBlock);

        // 큰 틀: 이 탭 출처는 그대로. 다른 탭 · 기본 브라우저로 보내는 것은 사용자가 시작한 이동만 — 스크립트 · meta refresh · 리다이렉트로
        // 브라우저를 열거나 탭을 바꿔치지 못하게
        core.NavigationStarting += (_, e) =>
        {
            var d = _policy.Main(e.Uri, tab);
            if (d.Action == NavAction.Allow) return;
            e.Cancel = true;
            var allowed = d.Action switch
            {
                NavAction.Switch => e.IsUserInitiated,
                NavAction.External => e.IsUserInitiated && !e.IsRedirected,
                _ => false,
            };
            Trace($"{tab} 큰 틀 이동 {d.Action}{(allowed ? "" : " 막음")} {Short(e.Uri)} (사용자 {e.IsUserInitiated}, 리다이렉트 {e.IsRedirected})");
            if (allowed) BeginInvoke(() => Route(d));
        };
        // 하위 틀(위젯 iframe · 그 안의 틀): srcdoc · 빈 틀 말고는 취소 (페이지 CSP frame-src 'none'과 이중)
        core.FrameNavigationStarting += (_, e) =>
        {
            if (NavigationPolicy.FrameAllowed(e.Uri)) return;
            e.Cancel = true;
            Trace($"{tab} 하위 틀 이동 막음 {Short(e.Uri)}");
        };
        // target=_blank 링크(호출 상세 · 대시보드에서 보기 · 앱에서 열기 등): 앱 출처면 그 탭, 밖이면 브라우저. 스크립트가 연 창은 무시.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            Trace($"{tab} 새 창 요청 {Short(e.Uri)} (사용자 {e.IsUserInitiated})");
            if (!e.IsUserInitiated) return;
            if (tab == AppTab.Chat && _policy.HouseRoom(e.Uri) is { } house)
            {
                BeginInvoke(() => OpenHouse(house)); // 놀이방 단추 — 따로 된 창 (방마다 하나)
                return;
            }
            var d = _policy.Main(e.Uri, tab);
            BeginInvoke(() => Route(d.Action == NavAction.Allow ? d with { Action = NavAction.Switch } : d));
        };
        // 사용자 프로토콜(ms-settings: 등) 실행은 이동 규칙과 별도로 한 번 더 막는다
        core.LaunchingExternalUriScheme += (_, e) =>
        {
            e.Cancel = true;
            Trace($"{tab} 외부 프로토콜 실행 막음 {Short(e.Uri)}");
        };
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        // 그 방을 열면(방 전환은 pushState라 SourceChanged로 온다) 안 본 실패 표시를 지운다
        // 설정 화면에 들어가고 나오면 탭 줄의 눌린 단추도 바꾼다 (4차 B1)
        if (tab == AppTab.Chat) core.SourceChanged += (_, _) => { UpdateTray(); UpdateTabs(); };
        var reloads = new ReloadLimit();
        core.ProcessFailed += (_, e) =>
        {
            var kind = e.ProcessFailedKind;
            BeginInvoke(() =>
            {
                if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                {
                    SetStatus("화면 엔진이 끝났습니다 — 앱을 다시 켜세요"); // 브라우저 프로세스는 새로 고침으로 돌아오지 않는다
                    return;
                }
                if (_closing || !ReloadLimit.BreaksPage(kind) || !reloads.Take(DateTimeOffset.Now))
                {
                    SetStatus($"화면 프로세스 오류({kind}) — F5로 새로 고침");
                    return;
                }
                Trace($"{tab} 화면 프로세스 오류({kind}) — 새로 고침");
                try
                {
                    core.Reload();
                    SetStatus($"화면 프로세스 오류({kind}) — 새로 고쳤습니다");
                }
                catch (Exception ex) when (ex is InvalidOperationException or COMException)
                {
                    SetStatus($"화면 프로세스 오류({kind}) — F5로 새로 고침"); // 그 사이 화면이 닫혔거나 엔진이 끝남
                }
            });
        };
    }

    private void Route(NavDecision d)
    {
        switch (d.Action)
        {
            case NavAction.Switch:
                ShowTab(d.Tab, d.Url);
                // 미니 창에서 누른 링크도 큰 창에 — 숨김 · 최소화뿐 아니라 다른 창 뒤에 있어도 앞으로 (C3)
                if (!Visible || WindowState == FormWindowState.Minimized || ActiveForm != this) BringUp();
                break;
            case NavAction.External when d.Url is { } url:
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Win32Exception ex)
                {
                    SetStatus("브라우저로 열지 못했습니다: " + ex.Message);
                }
                break;
        }
    }

    private void ShowTab(AppTab tab, string? url)
    {
        _tab = tab;
        if (tab == AppTab.Dashboard) _dashServer?.CheckAttached(); // 붙기만 한 대시보드는 따로 듣는 것이 없어 열 때 본다
        if (url is not null && tab != AppTab.Apps)
        {
            var view = tab == AppTab.Chat ? _chatView : _dashView;
            var ready = (tab == AppTab.Chat ? ChatError : DashError) is null && view.CoreWebView2 is not null;
            if (ready) view.CoreWebView2!.Navigate(url);
            else if (tab == AppTab.Dashboard) _dashPending = url; // 대시보드가 뜨면 그 주소로
            else _chatPending = url; // 채팅 서버가 뜨면 그 방으로 (토스트를 눌러 앱이 켜진 경우)
        }
        UpdateTabs();
        UpdateTray(); // 채팅 탭으로 돌아오면 보고 있는 방의 안 본 실패를 지운다
    }

    /// <summary>채팅 탭이 설정 화면(/Settings)을 보고 있는지 — 그때는 '채팅' 대신 '설정'이 눌린 모양 (4차 B1).</summary>
    private bool OnSettingsPage => _tab == AppTab.Chat && IsSettingsPage(_chatView.CoreWebView2?.Source, _chatUrl);

    internal static bool IsSettingsPage(string? source, Uri chatUrl) =>
        Uri.TryCreate(source, UriKind.Absolute, out var u) && Uri.Compare(u, chatUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0
        && string.Equals(u.AbsolutePath.TrimEnd('/'), "/Settings", StringComparison.OrdinalIgnoreCase);

    private void UpdateTabs()
    {
        _titleBar.CheckedTab = OnSettingsPage ? SettingsTabIndex : _tab switch { AppTab.Chat => ChatTabIndex, AppTab.Dashboard => DashTabIndex, _ => AppsTabIndex };
        _titleBar.SetTabEnabled(SettingsTabIndex, ChatError is null); // 채팅 화면이 준비되기 전에는 주소를 받을 곳이 없다
        var error = _tab switch { AppTab.Chat => ChatError, AppTab.Dashboard => DashError, _ => null }; // 앱 탭은 서버가 필요 없다
        _message.Text = error ?? "";
        _restart.Visible = _startError is null && (_tab == AppTab.Chat ? _chatServer : _dashServer) is { State: KeeperState.Down };
        _notice.Visible = error is not null;
        _chatView.Visible = _tab == AppTab.Chat && error is null;
        _dashView.Visible = _tab == AppTab.Dashboard && error is null;
        // Visible 읽기는 창이 숨으면(트레이) false라 쓰지 않는다 — 탭에 들어올 때만 연다
        var showApps = _tab == AppTab.Apps;
        if (showApps != _appsShown)
        {
            _appsShown = _apps.Visible = showApps;
            if (showApps) _apps.Open(); // 처음이면 웹 환경 · 마지막 사이트를 만든다
        }
    }

    /// <summary>상태 줄: 이번 글 + 계속 남는 경고(시작 설정 · 단축키). 다른 글이 경고를 덮지 않게 한 곳에서 붙인다.</summary>
    private void SetStatus(string text) =>
        _titleBar.Status = string.Join(" · ", new[] { text }.Concat(_warnings).Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>두 번째 실행 신호(앞으로 · --exit) (스레드 풀). 창이 닫히는 중이거나 핸들이 없으면 버린다.</summary>
    private void OnShowSignal(Action action)
    {
        if (_closing || !IsHandleCreated) return;
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // 그 사이 핸들이 없어짐 (ObjectDisposedException 포함)
        }
    }

    private void BringUp()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        UpdateTray();
    }

    // ---- 알림 · 트레이 (2-3 b) ----

    /// <summary>`/events` 신호마다 받은 방 목록 (UI 스레드). 앞 목록과 비교해 알리고 트레이를 바꾼다.</summary>
    private void OnRooms(IReadOnlyList<RoomState> rooms)
    {
        if (_closing) return;
        // 테마 저장(설정 화면 · 브라우저)도 앱 전체 신호를 보낸다 — 방이 없어도 (RoomHub.ProfilesChanged, 993ef3b338 C4)
        RefreshAppearance();
        var viewing = ViewingRoom();
        var notices = Notices.Diff(_rooms, rooms, viewing);
        _pet?.Update(_rooms, rooms, notices, viewing);
        _rooms = rooms.ToDictionary(r => r.Id);
        _roomList = rooms;
        _mini?.UpdateRooms(rooms);
        _unseenFailures.Update(notices, rooms, viewing);
        UpdateTray();
        if (notices.Count == 0) return;
        Trace("알림 " + string.Join(", ", notices.Select(n => $"{n.Kind} {n.RoomId}"))); // 방 ID만 (제목은 남기지 않음)
        if (_pet?.Showing == true) return; // 펫이 있으면 말풍선으로만 — 화면 구석에 둔 펫과 Windows 알림이 겹치지 않게
        if (ShowToasts(Toasts.For(notices, _notifyBody))) return;
        // 토스트를 못 띄우면(지원 안 되는 Windows · 등록 실패) 트레이 풍선으로
        var (title, text) = Notices.Balloon(notices, _notifyBody);
        _balloonRoom = Notices.RoomToOpen(notices);
        var icon = notices.Any(n => n.Kind == NoticeKind.Approval) ? ToolTipIcon.Warning
            : notices.Any(n => n.Kind == NoticeKind.Failed) ? ToolTipIcon.Error : ToolTipIcon.Info;
        _tray.ShowBalloonTip(5000, title, text.Length > 0 ? text : "(제목 없음)", icon);
    }

    private readonly LimitNotices _limitNotices = new(DateTimeOffset.Now);

    /// <summary>
    /// 한도 문턱 알림 목록 (UI 스레드). 새것만 알린다 — 펫이 보이면 펫 말풍선만(방 알림과 같은 규칙), 아니면 토스트(같은 Tag로 앞 것을 바꿈),
    /// 토스트를 못 띄우면 트레이 풍선. 방이 없으므로 누르면 큰 창만 연다.
    /// </summary>
    private void OnLimitAlerts(IReadOnlyList<LimitAlertRow> rows)
    {
        if (_closing) return;
        var fresh = _limitNotices.Update(rows);
        if (fresh.Count == 0) return;
        Trace("한도 알림 " + string.Join(", ", fresh.Select(a => a.Id)));
        var (title, text) = LimitNotices.Balloon(fresh);
        Announce(new PetSaying(NoticeKind.Limit, "한도 알림", title, text), "limits");
    }

    /// <summary>방이 아닌 알림 하나: 펫이 보이면 말풍선만, 아니면 토스트(같은 Tag로 앞 것을 바꿈), 못 띄우면 트레이 풍선.</summary>
    private void Announce(PetSaying saying, string tag)
    {
        if (_pet?.Showing == true)
        {
            _pet.Say(saying);
            return;
        }
        if (ShowToasts([new ToastSpec(null, saying.Room, saying.Preview ?? "", Tag: tag)])) return;
        _balloonRoom = null;
        _tray.ShowBalloonTip(5000, saying.Room, saying.Preview ?? "", ToolTipIcon.Warning);
    }

    // ---- 토스트 알림 ----

    /// <summary>토스트를 띄운 방 — 그 방을 열면 알림 센터에서 지운다.</summary>
    private readonly HashSet<string> _toastRooms = [];

    /// <summary>토스트 왼쪽 그림 (지휘자 프로필 그림을 png로 내려 둔 파일). 없으면 앱 아이콘.</summary>
    private string? _toastLogo, _logoUrl;

    /// <summary>방 열기를 기다리는 토스트 누르기 (앱이 켜지는 중 · 채팅 화면 준비 전).</summary>
    private string? _pendingToastRoom;

    private bool ShowToasts(IReadOnlyList<ToastSpec> toasts)
    {
        try
        {
            foreach (var t in toasts)
            {
                Toasts.Show(t, _toastLogo);
                if (t.RoomId is { } id) _toastRooms.Add(id);
            }
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            Trace("토스트 실패 — 풍선으로: " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }

    /// <summary>토스트를 누름 (백그라운드 스레드). 방 인자가 맞으면 그 방, 아니면 큰 창만. 창 준비 전이면 미뤄 둔다.</summary>
    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        var room = Toasts.RoomFrom(e.Argument);
        if (_closing) return;
        if (!IsHandleCreated)
        {
            _pendingToastRoom = room;
            return;
        }
        OnShowSignal(() => OpenRoom(room));
    }

    /// <summary>지휘자 프로필 그림을 토스트 로고로 내려 둔다 (주소가 바뀌었을 때만). 앱이 만든 이름 모양만, 실패하면 앱 아이콘.</summary>
    private async void LoadToastLogo(string? url)
    {
        if (url == _logoUrl) return;
        _logoUrl = url;
        if (url is null || !Toasts.IsProfileImagePath(url))
        {
            _toastLogo = null;
            return;
        }
        var dir = Path.Combine(_settings.DataFolder, "toast-images");
        var path = Path.Combine(dir, Toasts.CacheName(url));
        try
        {
            if (!File.Exists(path) && !await Toasts.SavePngAsync(await _http.GetByteArrayAsync(new Uri(_chatUrl, url), _cts.Token), path))
            {
                Trace("토스트 그림을 읽지 못함 — 앱 아이콘으로");
                path = null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            path = null;
        }
        if (_closing || url != _logoUrl) return; // 그 사이 또 바뀜
        _toastLogo = path;
        // 앞 그림 파일은 지운다 (그림을 바꿀 때마다 쌓이지 않게)
        try
        {
            foreach (var old in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.png") : [])
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 연결이 끊기면(서버 종료 · 다시 켜는 중) 앞 목록을 버리고 트레이를 "연결 끊김"으로. 다시 붙은 뒤 첫 목록은 조용히 받는다 —
    /// 서버를 다시 켜서 끊긴 턴을 "답 끝"으로 알리지 않게.
    /// </summary>
    private void OnConnection(bool connected)
    {
        if (_closing) return;
        if (connected)
        {
            _chatServer?.Connected();
            RefreshAppearance(); // 서버를 다시 켰으면 테마도 다시 (5차 b)
            return;
        }
        _ = _chatServer?.DisconnectedAsync();
        if (_rooms is null) return;
        _rooms = null;
        _pet?.Disconnected();
        _trayLevel = TrayLevel.Idle;
        _tray.Icon = _trayIcons[TrayLevel.Idle];
        _tray.Text = TrayStatus.Disconnected;
        Trace("채팅 서버 연결 끊김");
    }

    /// <summary>트레이 아이콘 · 도움말. 지금 보고 있는 방의 실패는 본 것으로.</summary>
    private void UpdateTray()
    {
        if (_closing || _rooms is null) return;
        var rooms = _rooms.Values.ToList();
        var viewing = ViewingRoom();
        _pet?.SetViewing(viewing);
        _unseenFailures.Update([], rooms, viewing);
        // 그 방을 보면 그 방 토스트를 알림 센터에서 지운다
        if (viewing is not null && _toastRooms.Remove(viewing))
        {
            try
            {
                Toasts.Remove(viewing);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                // 지우지 못해도 다음 알림이 Tag로 바꾼다
            }
        }
        var level = TrayStatus.Level(rooms, _unseenFailures.Ids);
        if (level != _trayLevel) Trace($"트레이 {_trayLevel} → {level}");
        _trayLevel = level;
        _tray.Icon = _trayIcons[level];
        _tray.Text = TrayStatus.Tooltip(rooms);
    }

    private TrayLevel _trayLevel = TrayLevel.Idle;

    /// <summary>창이 초점을 잃음 — 다음 앞 창이 정해진 뒤에 보고 있는 방을 다시 본다.</summary>
    private void ViewingChanged()
    {
        if (!_closing && IsHandleCreated) BeginInvoke(UpdateTray);
    }

    /// <summary>
    /// 사용자가 지금 보고 있는 채팅 방: 미니 창이 앞이면 그 방, 큰 창이 앞이고 채팅 탭이면 그 방. 아니면 null — 그 방도 알린다.
    /// </summary>
    private string? ViewingRoom()
    {
        if (_mini is { Visible: true } mini && ActiveForm == mini && mini.WindowState != FormWindowState.Minimized) return mini.Current;
        return Visible && WindowState != FormWindowState.Minimized && ActiveForm == this && _tab == AppTab.Chat && _chatView.CoreWebView2 is { } core
            ? RoomIdOf(core.Source, _chatUrl)
            : null;
    }

    // ---- 미니 창 · 전역 단축키 (2-3 c) ----

    /// <summary>
    /// 미니 창 보이기 · 숨기기 (트레이 메뉴 · 단축키 · 펫). 처음 부를 때 만든다 — 채팅 서버가 준비된 뒤에만.
    /// near가 있으면(펫을 누름) 그 옆에 roomId 방으로 연다 (결정 "미니 창 열기 · 닫기").
    /// </summary>
    private async void ToggleMini(string? roomId = null, Rectangle? near = null)
    {
        if (_closing) return;
        if (_env is null || _mini is null && ChatError is not null) // 이미 만든 미니 창은 서버가 꺼져 있어도 숨길 수 있다
        {
            SetStatus("채팅 서버가 준비되면 미니 창을 열 수 있습니다");
            return;
        }
        // 만드는 중에 또 부르면(트레이 · 단축키가 겹침) 무시 — 둘 다 Toggle하면 보였다 바로 숨는다
        if (_miniReady is { IsCompleted: false }) return;
        try
        {
            await (_miniReady ??= CreateMiniAsync(_env));
        }
        catch (Exception ex)
        {
            // async void라 여기서 다 받는다 — 다음에 다시 만든다
            _miniReady = null;
            if (!_closing) SetStatus("미니 창을 만들지 못했습니다: " + ex.Message);
            return;
        }
        if (_closing || _mini is null) return;
        if (near is { } pet) _mini.ToggleNear(pet, roomId);
        else _mini.Toggle();
        Trace($"미니 창 {(_mini.Visible ? "보임" : "숨김")} {_mini.Current}");
    }

    private async Task CreateMiniAsync(CoreWebView2Environment env)
    {
        var mini = new MiniForm(_chatUrl, Path.Combine(_settings.DataFolder, "desktop-mini.json"));
        try
        {
            mini.OpenInMain += OpenRoom;
            mini.ApplyTheme(_titleBar.Colors, Appearance.IsDark(_theme, Appearance.SystemDark()));
            mini.Activated += (_, _) => UpdateTray();
            mini.Deactivate += (_, _) => ViewingChanged();
            mini.CreateControl();
            await ConfigureAsync(mini.View, AppTab.Chat, env); // 큰 창과 같은 규칙 (다른 탭 · 밖 주소는 큰 창 · 브라우저로)
            mini.Attach();
            TrackFailure(mini.View);
        }
        catch
        {
            mini.Dispose(); // 실패한 창은 남기지 않는다 (C5)
            throw;
        }
        if (_closing)
        {
            mini.Dispose(); // 만드는 사이 앱이 닫힘 — 끝날 때 정리에서 빠지지 않게
            return;
        }
        _mini = mini;
        mini.UpdateRooms(_roomList);
    }

    /// <summary>
    /// 설정 Hotkey를 등록한다. 형식이 틀리거나 다른 프로그램이 쓰고 있으면 상태 줄에 남기고(서버 상태 뒤에 계속) 기록한다 —
    /// 실제 확인에서 Ctrl+Alt+Space가 이미 다른 프로그램 것이라 등록이 조용히 실패했다.
    /// </summary>
    private void RegisterHotkey()
    {
        if (string.IsNullOrWhiteSpace(_settings.Hotkey)) return; // 비우면 단축키 없음 (C9)
        var text = _settings.Hotkey.Trim();
        string? problem = null;
        if (Hotkey.Parse(text) is not { } key) problem = $"단축키 형식이 맞지 않습니다: {text} (예: Ctrl+Alt+Space)";
        else if (!(_hotkeyRegistered = RegisterHotKey(Handle, HotkeyId, key.Modifiers | Hotkey.NoRepeat, (uint)key.Key)))
            problem = Marshal.GetLastWin32Error() == ErrorHotkeyAlreadyRegistered
                ? $"단축키 {text}를 다른 프로그램이 쓰고 있습니다 — 트레이 메뉴의 미니 창을 쓰거나 desktop.json의 Hotkey를 바꾸세요"
                : $"단축키 {text}를 등록하지 못했습니다 (오류 {Marshal.GetLastWin32Error()})";
        Trace(problem ?? $"단축키 {text} 등록");
        if (problem is null) return;
        _warnings.Add(problem);
        SetStatus("");
    }

    private const int ErrorHotkeyAlreadyRegistered = 1409;

    /// <summary>핸들이 (다시) 만들어질 때마다 단축키를 등록한다 (C10).</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotkey();
        WindowFrame.SetDark(Handle, Appearance.IsDark(_theme, Appearance.SystemDark()));
        WindowFrame.Refresh(Handle); // 제목 영역 지우기를 처음 틀에도 (5차 b)
        UpdateMinimumSize();         // 좌우 테두리 폭은 틀이 생긴 뒤에야 안다
    }

    /// <summary>상태 줄에 서버 상태 뒤로 계속 보일 경고 (단축키 등).</summary>
    private readonly List<string> _warnings = [];

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam == HotkeyId)
        {
            ToggleMini();
            return;
        }
        // 테두리 없는 창 (5차 b): 제목 영역을 지우고, 맨 위 줄의 빈 곳을 제목 줄로 · 맨 위 띠를 위쪽 크기 조절로
        if (m.Msg == WindowFrame.WmNcCalcSize && m.WParam != IntPtr.Zero)
        {
            WindowFrame.CalcSize(ref m, msg => base.WndProc(ref msg), DeviceDpi);
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == WindowFrame.WmNcHitTest && m.Result == TitleLayout.HtClient)
        {
            var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
            m.Result = TitleLayout.FrameHit(p, ClientSize.Width, _titleBar.ResizeBand, WindowState == FormWindowState.Maximized, _titleBar.Bounds.Contains(p));
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        var maximized = WindowState == FormWindowState.Maximized;
        _titleBar.Maximized = maximized;
        _titleBar.ResizeBand = maximized ? 0 : WindowFrame.ResizeBorder(DeviceDpi);
    }

    // ---- 화면 테마 (5차 b) ----

    private readonly string _themePath;
    private AppTheme _theme;
    private int _appearanceRead;

    /// <summary>창 최소 폭: 기본 최소 크기와 맨 위 줄이 겹치지 않는 폭(+ 좌우 테두리) 중 큰 쪽. 배율이 바뀌면 다시.</summary>
    private void UpdateMinimumSize()
    {
        var frame = IsHandleCreated ? Width - ClientSize.Width : 0;
        MinimumSize = new Size(Math.Max(WindowPlacement.MinSize.Width, _titleBar.RequiredWidth + frame), WindowPlacement.MinSize.Height);
    }

    /// <summary>테마를 맨 위 줄 · 창 틀 · 화면 바탕 · WebView2 색 설정 · 미니 창에 입힌다.</summary>
    private void ApplyTheme(AppTheme theme)
    {
        _theme = theme;
        var dark = Appearance.IsDark(theme, Appearance.SystemDark());
        var colors = Appearance.Colors(dark);
        _titleBar.Colors = colors;
        BackColor = _body.BackColor = _notice.BackColor = _message.BackColor = colors.Page;
        _message.ForeColor = colors.Text;
        (_restart.BackColor, _restart.ForeColor) = (colors.Accent, colors.OnAccent);
        _chatView.DefaultBackgroundColor = _dashView.DefaultBackgroundColor = colors.Page; // 화면이 뜨기 전 흰 번쩍임 없게
        if (_chatView.CoreWebView2 is { } core) core.Profile.PreferredColorScheme = Appearance.Scheme(theme); // 두 탭 · 미니 창이 같은 프로필
        _apps.ApplyTheme(colors, Appearance.Scheme(theme)); // 앱 탭은 따로 된 프로필
        if (IsHandleCreated) WindowFrame.SetDark(Handle, dark);
        _mini?.ApplyTheme(colors, dark);
        _pet?.SetDark(dark);
    }

    /// <summary>
    /// 채팅 서버의 `/api/appearance`를 읽어 바뀌었으면 입힌다. 읽기가 겹치면 마지막 것만 — 늦게 온 옛 응답이 새 테마를 덮지 않게.
    /// 못 읽으면(서버 준비 전 · 옛 서버) 앞 테마 그대로.
    /// </summary>
    private async void RefreshAppearance()
    {
        if (_closing || ChatError is not null) return;
        var read = ++_appearanceRead;
        string json;
        try
        {
            json = await _http.GetStringAsync(new Uri(_chatUrl, "/api/appearance"), _cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        if (_closing || read != _appearanceRead) return;
        _notifyBody = Appearance.NotifyBody(json); // 알림에 답 앞부분 보이기 (설정 화면 토글, 기본 끔)
        LoadToastLogo(Appearance.ConductorImage(json));
        if (Appearance.Parse(json) is not { } theme || theme == _theme) return;
        Trace($"테마 {_theme} → {theme}");
        ApplyTheme(theme);
        Appearance.SaveLast(_themePath, theme);
    }

    /// <summary>알림 풍선에 답 앞부분을 보일지 — 서버 /api/appearance의 notifyBody. 읽기 전 · 못 읽으면 끔.</summary>
    private bool _notifyBody;

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // 밝게 · 어둡게 전환은 General로 온다 — 창 지표 · 로캘 · 전원 같은 다른 범주는 무시 (지휘자 검토 R1)
        if (_closing || e.Category != UserPreferenceCategory.General || _theme != AppTheme.System || !IsHandleCreated) return;
        if (InvokeRequired) BeginInvoke(() => ApplyTheme(_theme));
        else ApplyTheme(_theme);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>채팅 주소의 `/Room/{12자리 16진}`이면 방 ID.</summary>
    internal static string? RoomIdOf(string? url, Uri chatUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !NavigationPolicy.SameOrigin(u, chatUrl)) return null;
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts is ["Room", var id] && IsRoomId(id) ? id : null;
    }

    internal static bool IsRoomId(string? id) => id is { Length: 12 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>풍선을 누르면 큰 창을 열고 그 방으로. 방 ID는 서버가 준 값이지만 모양을 한 번 더 본다.</summary>
    private void OpenRoom(string? roomId)
    {
        BringUp();
        if (IsRoomId(roomId)) ShowTab(AppTab.Chat, new Uri(_chatUrl, "/Room/" + roomId).AbsoluteUri);
    }

    /// <summary>놀이방 창 (방마다 하나): 이미 있으면 앞으로, 없으면 채팅 탭과 같은 환경으로 새로 띄운다.</summary>
    private async void OpenHouse(string roomId)
    {
        if (_closing || _env is null) return;
        if (_houses.TryGetValue(roomId, out var open) && !open.IsDisposed)
        {
            if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
            open.Activate();
            return;
        }
        // 창마다 방 SSE를 하나씩 잡는다 — HTTP/1.1 한 호스트 연결 6개를 채팅 탭 · 미니 창과 나눠 쓰니 창 수를 막는다 (사용자 결정 "2개")
        if (_houses.Values.Count(w => !w.IsDisposed) >= MaxHouses)
        {
            SetStatus($"놀이방 창은 {MaxHouses}개까지 엽니다 — 다른 놀이방 창을 닫고 여세요");
            return;
        }
        var house = new HouseWindow(roomId, _policy, Trace);
        _houses[roomId] = house;
        house.FormClosed += (_, _) => { if (_houses.TryGetValue(roomId, out var w) && w == house) _houses.Remove(roomId); };
        try
        {
            house.Show();
            await house.OpenAsync(_env, _chatUrl);
            if (!house.IsDisposed) Trace($"놀이방 창 {roomId}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or WebView2RuntimeNotFoundException)
        {
            if (house.IsDisposed || _closing) return; // 띄우는 사이 창 · 앱이 닫힘 — 실패가 아니다
            Trace($"놀이방 창 못 띄움 {roomId}: {ex.Message}");
            house.Close();
            SetStatus("놀이방 창을 띄우지 못했습니다: " + ex.Message);
        }
    }

    private const int MaxHouses = 2;
    private readonly Dictionary<string, HouseWindow> _houses = new(StringComparer.Ordinal);

    /// <summary>트레이 메뉴 끝내기 — 진짜로 끈다 (도는 턴이 있으면 OnFormClosing이 묻는다).</summary>
    private void Exit()
    {
        if (_confirming) return; // 이미 묻는 중
        _exiting = true;
        Close();
    }

    private Process? _rebuild;

    private readonly RepoUpdate? _update;
    /// <summary>새 판을 받고 다시 켜졌으면 앞 앱을 빌드한 커밋.</summary>
    private readonly string? _updatedFrom;
    private bool _updating;
    /// <summary>지금 도는 배치는 도는 일이 멈춰도 되는지 이미 물은 것이다 (새 판을 받기 전에) — 받은 뒤 끄기를 취소하면 옛 서버가 새 파일을 읽는다.</summary>
    private bool _stopAgreed;

    /// <summary>새 판이 있으면 묻고 받은 뒤 <see cref="Rebuild"/>로 잇는다. 받지 못하면 까닭을 보이고 앱은 그대로 둔다.</summary>
    private async void UpdateAndRebuild(string batch, IReadOnlyList<string> args)
    {
        if (_updating || _confirming) return;
        if (_rebuild is { HasExited: false })
        {
            Rebuild(batch, args); // 이미 하는 중이라고 알린다
            return;
        }
        _updating = true;
        try
        {
            BringUp(); // 트레이에서 눌러도 보는 중인 것이 보이게
            SetStatus("새 판이 있는지 보는 중…");
            var found = await _update!.CheckAsync(RepoUpdate.BuiltCommit(Application.ExecutablePath), _cts.Token);
            ShowServerStatus();
            await OtherQuestionClosedAsync();
            if (found.Error is { } error)
            {
                Ask(error, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            for (var work = WorkToStop(); ;)
            {
                if (found.Question(work, AttachedServers()) is not { } question)
                {
                    Ask("이미 최신이에요.", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (Ask(question, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                var now = WorkToStop();
                if (!RunningWork.Grew(work, now)) break;
                work = now; // 묻는 동안 새로 시작한 일이 있다 — 그것까지 멈춰도 되는지 다시 묻는다
            }
            if (found.Commits > 0)
            {
                SetStatus("새 판을 받는 중…");
                var failed = await _update.MergeAsync();
                ShowServerStatus();
                await OtherQuestionClosedAsync();
                if (failed is not null)
                {
                    Ask(failed, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            Trace($"새 판 받기: 커밋 {found.Commits}개, publish {found.Publish}, 앱 옛 판 {found.Stale}");
            Rebuild(batch, args, found.Publish, found.From);
        }
        catch (OperationCanceledException)
        {
            // 보는 중에 앱을 껐다
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Ask("새 판을 받지 못했어요.\n\n" + ex.Message, MessageBoxButtons.OK, MessageBoxIcon.Warning); // 게시 폴더 설정을 읽지 못함
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>새 판을 받고 다시 켜졌으면 결과를 알린다: 사람이 할 일이 있으면 창, 없으면 풍선.</summary>
    private async Task TellUpdatedAsync()
    {
        if (_updatedFrom is null || _update is null || _closing) return;
        try
        {
            var result = await _update.ResultAsync(_updatedFrom, RepoUpdate.BuiltCommit(Application.ExecutablePath), AttachedServers(),
                screenFailed: Environment.GetEnvironmentVariable("HB_SCREEN_FAILED") is not null, _cts.Token); // 배치가 적는다
            await OtherQuestionClosedAsync();
            if (result.NeedsAttention)
            {
                Ask(result.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _balloonRoom = null;
            _tray.ShowBalloonTip(5000, "HB Chat", result.Text, ToolTipIcon.Info);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            Trace("새 판 결과를 알리지 못함: " + ex.Message);
        }
    }

    /// <summary>새 콘솔의 배치가 `--exit`로 이 앱을 끄고 빌드한 뒤 다시 켠다. 도는 일이 있으면 그때 OnFormClosing이 묻는다.</summary>
    private void Rebuild(string batch, IReadOnlyList<string> args, bool publish = false, string? updatedFrom = null)
    {
        if (_rebuild is { HasExited: false })
        {
            SetStatus("이미 다시 빌드하는 중입니다 — 열린 콘솔 창을 보세요"); // 배치가 둘 돌면 같은 폴더를 함께 빌드한다
            return;
        }
        Trace("다시 빌드하고 켜기");
        try
        {
            _rebuild?.Dispose(); _rebuild = null;
            _stopAgreed = updatedFrom is not null;
            _rebuild = Process.Start(RebuildCommand.Create(batch, args, _settings, publish, updatedFrom));
        }
        catch (Win32Exception ex)
        {
            SetStatus("다시 빌드하고 켜기를 시작하지 못했습니다: " + ex.Message);
        }
    }

    /// <summary>이동 결정 기록 (logs/desktop.log) — 막거나 옮긴 것만.</summary>
    private void Trace(string line)
    {
        try
        {
            lock (_traceGate)
            {
                Directory.CreateDirectory(_settings.LogFolder);
                File.AppendAllText(Path.Combine(_settings.LogFolder, "desktop.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 기록을 못 해도 동작은 그대로
        }
    }

    /// <summary>기록용 주소: 쿼리 · 조각은 빼고(막힌 유출 시도의 글 · 링크의 토큰이 로그에 남지 않게 — d459e3af9b C6) 앞 160자.</summary>
    internal static string Short(string? url)
    {
        if (url is null) return "(없음)";
        var s = Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
            ? u.GetLeftPart(UriPartial.Path)
            : url.Split('?', '#')[0];
        return s.Length > 160 ? s[..160] + "…" : s;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 묻는 창이 떠 있는 동안 또 닫기가 오면(트레이 끝내기 · --exit · 닫기) 무시한다 — 확인 창이 겹치지 않게
        if (_confirming && e.CloseReason != CloseReason.WindowsShutDown)
        {
            e.Cancel = true;
            return;
        }
        // 닫기(X)는 트레이로 숨긴다 (2-3 b). 끝내기는 트레이 메뉴 · Windows 종료. 숨길 때 안내 풍선은 띄우지 않는다 (사용자 요청 2026-10-29)
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        // 이 앱이 띄운 채팅 서버에 도는 턴 · 백그라운드 작업이 있거나 있는지 모르면 묻는다 — 끄면 서버와 claude가 같이 끝나 멈춘다.
        // Windows 종료 때 · 서버가 이미 끝났을 때는 묻지 않는다.
        var agreed = _stopAgreed && _rebuild is { HasExited: false };
        if (e.CloseReason != CloseReason.WindowsShutDown && !agreed && OwnsChatServer
            && RunningWork.ExitQuestion(ReadRunning()) is { } question
            && Ask(question, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            e.Cancel = true;
            _exiting = false;
            return;
        }
        _closing = true;
        _cts.Cancel(); // 서버 지켜보기를 멈춘다 — 끄는 중에 꺼진 서버를 다시 켜지 않게
        _mini?.CloseForExit(); // 미니 창 위치를 남기고 진짜 닫는다
        _pet?.Dispose(); // 펫 창 · 말풍선도 같이 (위치는 끌 때마다 저장)
        _pet = null;
        foreach (var house in _houses.Values.ToList()) house.Close(); // 놀이방 창도 같이
        _houses.Clear();
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        new WindowPlacement(bounds.X, bounds.Y, bounds.Width, bounds.Height, WindowState == FormWindowState.Maximized).Save(_placementPath);
        base.OnFormClosing(e);
    }

    /// <summary>끄면 채팅 서버도 끝나는지 (이 앱이 띄웠고 아직 돎).</summary>
    private bool OwnsChatServer => _chatServer?.Server is { OwnedAlive: true };

    /// <summary>창 앞에 묻거나 알린다. 예 · 아니요면 기본 단추는 아니요. 떠 있는 동안 다른 묻는 창 · 끄기가 겹치지 않게 한다.</summary>
    private DialogResult Ask(string text, MessageBoxButtons buttons, MessageBoxIcon icon)
    {
        if (!Visible) BringUp();
        _confirming = true;
        try
        {
            return MessageBox.Show(this, text, "HB Chat", buttons, icon,
                buttons == MessageBoxButtons.YesNo ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1);
        }
        finally
        {
            _confirming = false;
        }
    }

    /// <summary>기다린 뒤 창을 띄우기 전에: 그 사이 뜬 끄기 확인 창이 닫힐 때까지 기다린다. 끄기로 했으면 OperationCanceledException.</summary>
    private async Task OtherQuestionClosedAsync()
    {
        while (_confirming) await Task.Delay(200, _cts.Token);
        _cts.Token.ThrowIfCancellationRequested();
    }

    /// <summary>이 앱이 켜지 않고 붙기만 한 서버 — 앱과 같이 꺼지지 않아 배치가 새로 빌드하지 못한다.</summary>
    private List<string> AttachedServers()
    {
        var names = new List<string>();
        if (_chatServer is { State: KeeperState.Up, Server.Owned: false }) names.Add("채팅 서버");
        if (_dashServer is { State: KeeperState.Up, Server.Owned: false }) names.Add("대시보드");
        return names;
    }

    /// <summary>앱을 끄면 멈출 일. 채팅 서버를 이 앱이 띄우지 않았으면 없음, 모르면 null.</summary>
    private RunningWork? WorkToStop() => OwnsChatServer ? ReadRunning() : new RunningWork(0, 0);

    /// <summary>끄면 멈출 일. 2초 안에 답이 없거나 오류면 null (모름).</summary>
    private RunningWork? ReadRunning()
    {
        try
        {
            var task = Task.Run(() => _http.GetStringAsync(new Uri(_chatUrl, "/api/rooms")));
            return task.Wait(TimeSpan.FromSeconds(2)) ? RoomStates.Running(task.Result) : null;
        }
        catch (AggregateException)
        {
            return null;
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_hotkeyRegistered) UnregisterHotKey(Handle, HotkeyId);
        _hotkeyRegistered = false;
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mini?.Dispose();
            _pet?.Dispose();
            _closing = true;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; // 정적 이벤트 — 안 빼면 창이 남는다
            ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
            _showWait?.Unregister(null);
            _exitWait?.Unregister(null);
            _cts.Cancel();
            _watcher?.Dispose();
            _tray.Visible = false; // 안 지우면 트레이에 빈 아이콘이 남는다
            _tray.Dispose();
            _trayMenu.Dispose(); // NotifyIcon.Dispose가 메뉴는 해제하지 않는다
            _trayIcons.Dispose();
            _chatView.Dispose();
            _dashView.Dispose();
            _http.Dispose();
            _job?.Dispose(); // 앱이 띄운 서버 · claude 트리를 끝낸다
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
}
