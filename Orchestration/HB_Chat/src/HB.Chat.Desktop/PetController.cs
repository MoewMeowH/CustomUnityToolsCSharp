namespace HB.Chat.Desktop;

/// <summary>
/// 바탕화면 펫 묶음: 설정(desktop-pet.json) · 펫 고르기 · 시트 읽기 · 표정 그림 받기 · 오른쪽 메뉴 · 말풍선.
/// 큰 창(MainForm)이 방 목록이 올 때마다 <see cref="Update"/>, 끊기면 <see cref="Disconnected"/>를 부른다. UI 스레드에서만 쓴다.
/// </summary>
public sealed class PetController : IDisposable
{
    private readonly PetForm _form = new();
    private readonly PetBubble _bubble = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _petMenu = new("펫");
    private readonly ToolStripMenuItem _sizeMenu = new("크기");
    private readonly ToolStripMenuItem _moveItem = new("움직이기 (스프라이트 펫만)") { ToolTipText = "쉼일 때 바닥을 걸어 다닙니다 — 실행 · 승인 · 질문이 오거나 누르면 멈춤" };
    private readonly string _settingsPath, _builtinDir, _dataPetsDir;
    private readonly string? _codexPetsDir;
    private readonly Uri _chatUrl;
    private readonly HttpClient _http;
    private readonly Action<string> _log;
    private readonly Dictionary<string, Image?> _faces = new(StringComparer.Ordinal);
    private PetSettings _settings;
    private PetSprite? _sprite;
    private string? _loadedPet, _shownPet;
    private bool _disposed;
    private readonly HashSet<string> _fetching = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _failed = new(StringComparer.Ordinal);
    private RoomState? _room;
    // 기다림 말풍선: 마지막 방 목록(끊기면 빈 목록) · 보고 있는 방 · 말풍선을 눌러 숨긴 방
    private IReadOnlyList<RoomState> _rooms = [];
    private string? _viewing;
    private HashSet<string> _dismissed = [];
    private string? _faceUrl;
    private bool _dark;
    /// <summary>펫이 있는 모니터를 덮은 전체 화면 창 — 있는 동안 펫 · 말풍선을 숨긴다 (펫 켬/끔 설정은 그대로).</summary>
    private ScreenWindow? _covering;

    // ---- 늘 위 지키기 (2026-11-03 사용자 확인: 사진 앱을 열면 펫이 모든 창 뒤 바탕화면 쪽으로 밀림, 보이기를 껐다 켜야 돌아옴) ----
    /// <summary>포그라운드 창이 바뀐 뒤 0.3초 · 1.5초에 다시 세운다 (사진 앱은 펫보다 늦게 그려진다 — 사용자 관찰).</summary>
    private readonly System.Windows.Forms.Timer _raiseSoon = new() { Interval = 300 }, _raiseLater = new() { Interval = 1500 };
    /// <summary>다른 길로 밀려도 오래 뒤에 남지 않게 3초마다.</summary>
    private readonly System.Windows.Forms.Timer _raiseEvery = new() { Interval = 3000 };
    private readonly ForegroundWatcher _foreground;
    private DateTime _lastFailLog = DateTime.MinValue;
    private int _lastFailCode;

    /// <summary>펫을 눌렀다 — 열 방(<see cref="PetMood.ClickRoom"/>, 없으면 null)과 펫 자리.</summary>
    public event Action<string?, Rectangle>? Clicked;

    /// <summary>"펫 보이기"가 바뀜 (트레이 메뉴 체크를 맞추라고).</summary>
    public event Action<bool>? VisibleChanged;

    /// <summary>오른쪽 메뉴 "미니 창".</summary>
    public event Action? MiniRequested;

    public PetController(string dataFolder, Uri chatUrl, HttpClient http, Action<string> log)
    {
        _settingsPath = Path.Combine(dataFolder, "desktop-pet.json");
        _dataPetsDir = Path.Combine(dataFolder, "pets");
        _builtinDir = Path.Combine(AppContext.BaseDirectory, "Pets"); // 내장 펫 폴더들 (원본 대시보드 IconPack/Pets — csproj가 복사)
        _codexPetsDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? Path.Combine(home, ".codex", "pets") : null;
        _chatUrl = chatUrl;
        _http = http;
        _log = log;
        _settings = PetSettings.Load(_settingsPath);

        _form.Clicked += () => Clicked?.Invoke(PetMood.ClickRoom(_rooms, _viewing, _dismissed, _room), _form.Bounds);
        _form.Moved += () => Save(_settings with { X = _form.Left, Y = _form.Top });
        _form.Relocated += () => _bubble.Follow(_form.Bounds); // 끌기 중에도 말풍선이 따라온다 (실제 확인 2026-10-29)
        _bubble.StayDismissed += () =>
        {
            _dismissed.UnionWith(PetMood.WaitingRooms(_rooms, _viewing, _dismissed).Select(r => r.Id));
            ShowWaiting();
        };
        _menu.Items.Add("미니 창", null, (_, _) => MiniRequested?.Invoke());
        _menu.Items.Add(_petMenu);
        _menu.Items.Add(_sizeMenu);
        foreach (var (label, size) in new[] { ("작게", PetSettings.Small), ("보통", PetSettings.Medium), ("크게", PetSettings.Large) })
            _sizeMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => SetSize(size)) { Tag = size });
        _moveItem.Click += (_, _) => SetMove(!_settings.Move);
        _menu.Items.Add(_moveItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("펫 숨기기", null, (_, _) => SetVisible(false));
        _menu.Opening += (_, _) => { _form.StopWalking(); FillMenus(); }; // 메뉴가 떠 있는 동안은 걷지 않는다 (PetForm.Resting)
        _form.ContextMenuStrip = _menu;

        Layered.Failed += OnLayeredFailed;
        _raiseSoon.Tick += (_, _) => { _raiseSoon.Stop(); CheckFullScreen(); RaiseTopmost(); };
        _raiseLater.Tick += (_, _) => { _raiseLater.Stop(); CheckFullScreen(); RaiseTopmost(); };
        _raiseEvery.Tick += (_, _) => { CheckFullScreen(); RaiseTopmost(); };
        _raiseEvery.Start();
        _foreground = new ForegroundWatcher(() =>
        {
            if (_disposed) return;
            CheckFullScreen();
            _raiseSoon.Stop(); _raiseSoon.Start();
            _raiseLater.Stop(); _raiseLater.Start();
        });
    }

    /// <summary>펫 · 말풍선을 늘 위 맨 앞으로 (말풍선이 펫 위). 오른쪽 메뉴가 떠 있으면 하지 않는다 — 메뉴를 덮지 않게.</summary>
    private void RaiseTopmost()
    {
        if (_disposed || !Showing || _menu.Visible) return;
        Layered.RaiseTopmost(_form);
        Layered.RaiseTopmost(_bubble);
    }

    /// <summary>펫이 있는 모니터를 전체 화면 창이 덮으면 숨기고, 끝나면 되돌린다. 펫을 잡고 있는 동안은 미룬다 — 끌던 펫이 손에서 사라지지 않게.</summary>
    private void CheckFullScreen()
    {
        if (_disposed || !_settings.Visible || _menu.Visible || _form.Held) return;
        FindCovering();
        if (_covering is null == _form.Visible) return;
        if (_covering is null) ShowPet();
        else HidePet();
    }

    private void FindCovering() =>
        _covering = FullScreen.Next(_covering is { } c ? ScreenWindow.Read(c.Handle) : null, ScreenWindow.Foreground(), Screen.FromRectangle(_form.Bounds).Bounds);

    /// <summary>펫과 기다림 말풍선을 보인다 — 전체 화면 창이 덮고 있으면 그 창이 끝난 뒤에.</summary>
    private void ShowPet()
    {
        FindCovering();
        if (_covering is not null) return;
        _form.Show();
        ShowWaiting();
    }

    private void HidePet()
    {
        _form.Hide();
        _bubble.Quiet();
    }

    /// <summary>그림 올리기 실패: 오류 번호를 로그에 (같은 번호는 1분에 한 번).</summary>
    private void OnLayeredFailed(Form form, int code)
    {
        if (_disposed || form != _form && form != _bubble) return;
        var now = DateTime.UtcNow;
        if (code == _lastFailCode && now - _lastFailLog < TimeSpan.FromMinutes(1)) return;
        _log($"{(form == _form ? "펫" : "말풍선")} 그림 올리기 실패 (UpdateLayeredWindow, Win32 오류 {code})");
        (_lastFailCode, _lastFailLog) = (code, now);
    }

    public bool Visible => _settings.Visible;

    /// <summary>지금 화면에 있어 말풍선을 띄울 수 있다 — 이때는 Windows 알림을 띄우지 않는다.</summary>
    public bool Showing => _settings.Visible && _form.Visible;

    /// <summary>처음 보이기 (큰 창이 뜬 뒤). 설정이 꺼져 있으면 숨긴 채.</summary>
    public void Start(bool dark)
    {
        _dark = dark;
        _form.SetMotion(_settings.Move);
        LoadPet();
        Place();
        if (_settings.Visible) ShowPet();
    }

    public void SetDark(bool dark)
    {
        _dark = dark;
        _bubble.SetDark(dark);
    }

    /// <summary>사용자가 보고 있는 방이 바뀜 (없으면 null) — 그 방의 기다림은 말풍선에서 뺀다.</summary>
    public void SetViewing(string? roomId)
    {
        if (_viewing == roomId) return;
        _viewing = roomId;
        ShowWaiting();
    }

    /// <summary>승인 · 질문을 기다리는 방이 있는 동안 말풍선을 남긴다.</summary>
    private void ShowWaiting()
    {
        if (Showing) _bubble.Stay(PetMood.Waiting(PetMood.WaitingRooms(_rooms, _viewing, _dismissed)), _form.Bounds, _dark);
    }

    public void SetVisible(bool visible)
    {
        if (_settings.Visible == visible) return;
        Save(_settings with { Visible = visible });
        if (visible) { Place(); ShowPet(); }
        else HidePet();
        VisibleChanged?.Invoke(visible);
    }

    /// <summary>방 목록이 왔다 (before = 앞 목록, 처음이면 null). 따라갈 방 · 동작 · 표정 그림 · 말풍선을 맞춘다. viewing은 보고 있는 방.</summary>
    public void Update(IReadOnlyDictionary<string, RoomState>? before, IReadOnlyList<RoomState> rooms, IReadOnlyList<Notice> notices, string? viewing)
    {
        (_rooms, _viewing) = (rooms, viewing);
        _dismissed = PetMood.StillDismissed(_dismissed, rooms);
        _form.SetDim(false);
        var room = PetMood.Pick(rooms);
        // 한 번 동작은 따라가던 방 기준 — 그 방의 뒤 상태로 (끝난 방이 목록에서 다른 방에 밀려도 손을 흔든다)
        var watched = _room is not null && rooms.FirstOrDefault(r => r.Id == _room.Id) is { } same ? same : null;
        var burst = PetMood.Burst(before is not null && _room is not null && before.TryGetValue(_room.Id, out var was) ? was : null, watched);
        _room = room;
        _form.SetSteady(PetMood.Steady(room));
        if (burst is { } once) _form.PlayOnce(once);
        if (_sprite is null) ShowFace(room);
        if (Showing && PetMood.Bubble(notices) is { } saying) _bubble.Say(saying, _form.Bounds, _dark);
        ShowWaiting();
    }

    /// <summary>방 알림이 아닌 말풍선 하나 (한도 문턱). 펫이 보일 때만.</summary>
    public void Say(PetSaying saying)
    {
        if (Showing) _bubble.Say(saying, _form.Bounds, _dark);
    }

    /// <summary>채팅 서버와 끊김: 쉬는 흐린 모습, 기다림 말풍선도 거둔다.</summary>
    public void Disconnected()
    {
        _rooms = [];
        ShowWaiting();
        _room = null;
        _form.SetSteady(PetAction.Idle);
        _form.SetDim(true);
    }

    // ---- 펫 고르기 · 읽기 ----

    private IReadOnlyList<PetSource> Sources() => PetSources.Find(_builtinDir, _codexPetsDir, _dataPetsDir);

    /// <summary>고른 펫을 읽는다. 없어졌거나 못 읽으면 기본 펫, 그것도 안 되면 표정 그림 (이유는 로그).</summary>
    private void LoadPet()
    {
        var sources = Sources();
        var key = PetSources.Resolve(_settings.Pet, sources);
        if (key == _loadedPet) return;
        _loadedPet = key;
        var old = _sprite;
        _sprite = null;
        _shownPet = PetSources.Faces;
        if (key != PetSources.Faces)
        {
            var fallback = PetSources.Resolve(null, sources); // 고른 펫을 못 읽으면 기본 내장 펫 (PetSources.DefaultPet)
            foreach (var source in new[] { sources.FirstOrDefault(s => s.Key == key), sources.FirstOrDefault(s => s.Key == fallback) }.OfType<PetSource>().Distinct())
            {
                try
                {
                    _sprite = PetSprite.Load(source.Path, source.Version);
                    _shownPet = source.Key; // 메뉴 체크는 실제로 보이는 펫 (기본 펫으로 넘어간 경우 — 지휘자 리뷰 K4)
                    break;
                }
                // FormatException: WPF가 형식 오류를 FileFormatException으로 감싸 던지는 경우 (/self-review b280752387 C1 — 이 PC의 깨진 webp는 COMException).
                // 놓치면 MainForm 생성자(Start)에서 나 앱이 뜨지 않았다
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or FormatException
                                               or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    _log($"펫 {source.Key}를 읽지 못함: {ex.GetType().Name}: {ex.Message}"); // WebP 디코더가 없는 PC 등
                }
            }
        }
        _form.UseSprite(_sprite);
        old?.Dispose();
        if (_sprite is null) ShowFace(_room);
        _form.SetPetSize(_settings.WindowSize(_sprite is not null));
    }

    /// <summary>표정 그림 모드: 따라가는 방 줄의 faceUrl을 받아 그린다 (주소마다 한 번 받아 둔다). 없으면 표정 이름 판.</summary>
    /// <remarks>
    /// 같은 주소는 한 번만 받고(받는 중이면 기다리지 않고 판 글자), 실패한 주소는 1분 뒤에 다시 받는다. 캐시가 차면 지금 그림만 남기고 Dispose한다.
    /// 컨트롤러가 정리된 뒤 끝난 받기는 버린다.
    /// </remarks>
    private async void ShowFace(RoomState? room)
    {
        var url = room?.FaceUrl;
        var label = room is null ? "HB" : room.IsApproval ? "승인?" : room.IsBusy ? "생각 중" : "쉼";
        var same = url == _faceUrl;
        _faceUrl = url;
        if (url is null || !url.StartsWith('/') || url.StartsWith("//", StringComparison.Ordinal))
        {
            _form.UseFace(null, label);
            return;
        }
        if (_faces.TryGetValue(url, out var cached))
        {
            if (!same) _form.UseFace(cached, label);
            return;
        }
        if (_fetching.Contains(url) || _failed.TryGetValue(url, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(1))
        {
            _form.UseFace(null, label); // 받는 중 · 막 실패함 — 판 글자는 지금 상태로
            return;
        }
        _fetching.Add(url);
        Image? image = null;
        try
        {
            var bytes = await _http.GetByteArrayAsync(new Uri(_chatUrl, url));
            if (bytes.Length <= 8 * 1024 * 1024) image = Image.FromStream(new MemoryStream(bytes)); // png · gif (스티커 팩) — 스트림은 그림과 같이 산다
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            _log($"표정 그림을 받지 못함: {ex.GetType().Name}");
        }
        finally { _fetching.Remove(url); }
        if (_disposed)
        {
            image?.Dispose();
            return;
        }
        if (image is null)
        {
            _failed[url] = DateTime.UtcNow;
            if (_faceUrl == url && _sprite is null) _form.UseFace(null, label);
            return;
        }
        _failed.Remove(url);
        if (_faces.Count >= 64) // 팩을 자주 바꿔도 커지지 않게 — 지금 보이는 그림 말고는 Dispose
        {
            var keep = _faceUrl is { } now && _faces.TryGetValue(now, out var showing) ? showing : null;
            foreach (var (_, old) in _faces) if (!ReferenceEquals(old, keep)) old?.Dispose();
            _faces.Clear();
            if (keep is not null) _faces[_faceUrl!] = keep;
        }
        _faces[url] = image;
        if (_faceUrl == url && _sprite is null) _form.UseFace(image, label);
    }

    // ---- 메뉴 · 설정 ----

    private void FillMenus()
    {
        _petMenu.DropDownItems.Clear();
        var current = _shownPet;
        foreach (var source in Sources())
            _petMenu.DropDownItems.Add(new ToolStripMenuItem(source.Label, null, (_, _) => SetPet(source.Key)) { Checked = source.Key == current });
        _petMenu.DropDownItems.Add(new ToolStripMenuItem("표정 그림 (방 스티커 팩)", null, (_, _) => SetPet(PetSources.Faces)) { Checked = current == PetSources.Faces });
        _petMenu.DropDownItems.Add(new ToolStripSeparator());
        _petMenu.DropDownItems.Add("펫 폴더 열기", null, (_, _) => OpenPetsFolder());
        foreach (ToolStripMenuItem item in _sizeMenu.DropDownItems) item.Checked = item.Tag is int size && size == _settings.Size;
        _moveItem.Checked = _settings.Move;
    }

    /// <summary>"움직이기" 켜고 끄기 — 저장하고 바로 반영 (끄면 걷던 자리에서 멈춤).</summary>
    private void SetMove(bool move)
    {
        Save(_settings with { Move = move });
        _form.SetMotion(move);
    }

    private void SetPet(string key)
    {
        _form.StopWalking(); // 걷던 자리를 먼저 저장 — Place가 옛 자리로 돌리지 않게
        Save(_settings with { Pet = key });
        _faceUrl = null;
        LoadPet();
        Place();
    }

    private void SetSize(int size)
    {
        _form.StopWalking();
        Save(_settings with { Size = size });
        _form.SetPetSize(_settings.WindowSize(_sprite is not null));
        Place();
    }

    /// <summary>데이터 폴더 pets/를 연다 (없으면 만든다) — 시트 폴더(spritesheet.webp + pet.json)를 넣는 곳.</summary>
    private void OpenPetsFolder()
    {
        try
        {
            Directory.CreateDirectory(_dataPetsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{_dataPetsDir}\"") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log($"펫 폴더를 열지 못함: {ex.Message}");
        }
    }

    /// <summary>저장한 자리(보이는 화면 안이면)나 기본 자리로.</summary>
    private void Place()
    {
        var size = _settings.WindowSize(_sprite is not null);
        var primary = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        _form.Location = PetPlace.Start(_settings, size, [.. Screen.AllScreens.Select(s => s.WorkingArea)], primary);
        _form.SetPetSize(size);
    }

    private void Save(PetSettings settings)
    {
        _settings = settings;
        settings.Save(_settingsPath);
    }

    public void Dispose()
    {
        _disposed = true;
        Layered.Failed -= OnLayeredFailed; // 정적 이벤트 — 안 빼면 정리된 컨트롤러가 남는다
        _foreground.Dispose();
        _raiseSoon.Dispose();
        _raiseLater.Dispose();
        _raiseEvery.Dispose();
        _bubble.Dispose();
        _form.Dispose();
        _menu.Dispose();
        _sprite?.Dispose();
        foreach (var image in _faces.Values) image?.Dispose();
    }
}
