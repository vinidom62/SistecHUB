using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SistecHub.Core;

namespace SistecHub.Modulos.AcessoRemoto;

internal enum AcessoRemotoConnectionPhase
{
    Stopped,
    Connecting,
    ConnectedWaiting,
    SessionActive,
    Reconnecting,
    Error,
}

internal sealed record AcessoRemotoChatEntry(
    string Sender,
    string Text,
    string Time,
    bool IsFromTechnician,
    bool IsSystemEvent = false);

internal sealed record AcessoRemotoStateSnapshot(
    AcessoRemotoConnectionPhase Phase,
    string ServerUrl,
    string AssignedId,
    string FormattedId,
    string Password,
    bool IsSessionActive,
    bool IsInputBlocked,
    int SelectedMonitorIndex,
    int Fps,
    int Quality,
    string StatusText,
    string? LastError,
    IReadOnlyList<AcessoRemotoMonitorInfo> Monitors,
    string? ConnectedTechnicianName = null,
    string? ConnectedTechnicianAvatar = null,
    DateTimeOffset? SessionStartTime = null,
    string UnattendedPassword = "",
    bool HasUnattendedPassword = false);

internal static class AcessoRemotoAgentService
{
    static readonly object SyncRoot = new();
    static readonly List<AcessoRemotoChatEntry> ChatHistory = new();

    static CancellationTokenSource? _serviceCts;
    static CancellationTokenSource? _connectionCycleCts;
    static Task? _workerTask;
    static SafeWebSocketConnection? _activeConnection;
    static SafeWebSocketConnection? _activeFileConnection;
    static string? _activeSessionToken;

    static AcessoRemotoConnectionPhase _phase = AcessoRemotoConnectionPhase.Stopped;
    static string _serverUrl = AppSettingsStore.DefaultRemotoServerUrl;
    static string _assignedId = "";
    static string _requestedId = "";
    static string _password = "";
    static string _unattendedPassword = "";
    static bool _isSessionActive;
    static bool _isInputBlocked;
    static string? _connectedTechnicianName;
    static string? _connectedTechnicianAvatar;
    static DateTimeOffset? _sessionStartTime;
    static int _selectedMonitorIndex;
    static int _fps = 25;
    static int _quality = 70;
    static string _statusText = "Parado";
    static string? _lastError;
    static List<AcessoRemotoMonitorInfo> _monitors = new();
    static List<AcessoRemotoClipboardFileItem> _hostAdvertisedFiles = new();
    static readonly ConcurrentDictionary<string, RemoteClipboardPullStream> ActiveClipboardPullStreams = new();
    static readonly ConcurrentDictionary<string, CancellationTokenSource> ActiveOutgoingTransferCts = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, CancellationTokenSource> ActiveIncomingUploadCts = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, string> ActiveIncomingUploadPaths = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, long> CancelledTransferIds = new(StringComparer.Ordinal);
    static Thread? _clipboardMonitorThread;
    static ApplicationContext? _clipboardAppContext;

    public static event EventHandler? StateChanged;
    public static event EventHandler<AcessoRemotoChatEntry>? ChatMessageAdded;
    public static event EventHandler? SessionStarted;
    public static event EventHandler? SessionEnded;

    private static RemoteCursorState? _lastSentCursorState;
    private static AcessoRemotoScreenCapturer? _currentCapturer;
    private static long _lastFileActivityTick;
    private static long _lastGlpiSyncSuccessTick;
    private static volatile bool _viewerSupportsTiles;
    private static volatile bool _viewerSupportsBinaryFiles;
    private static volatile bool _viewerSupportsFileFlowControl;
    private static volatile bool _viewerSupportsAudio;
    private static volatile bool _audioEnabledByViewer = true;
    private static volatile bool _hostAudioAvailable = true;
    private static volatile string? _hostAudioUnavailableReason;
    private static volatile bool _videoQualityAuto = true;
    private static volatile int _videoQualityManual = 70;
    private static volatile int _videoFpsOverride;
    private static volatile float _videoScaleFactorManual = 1.0f;
    private static int _forceNextKeyFrame;
    private static readonly AcessoRemotoTransferFlowController TransferFlowController = new();

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint uPeriod);

    public static bool IsRunning
    {
        get
        {
            lock (SyncRoot)
            {
                return _workerTask is { IsCompleted: false };
            }
        }
    }

    static AcessoRemotoAgentService()
    {
        AcessoRemotoClientPriorityMonitor.PriorityChanged += OnClientPriorityChanged;
        AcessoRemotoClientPriorityMonitor.ClientPhysicalActivityOccurred += OnClientPhysicalActivityOccurred;
    }

    private static void OnClientPhysicalActivityOccurred(int x, int y)
    {
        TriggerImmediateCursorSend();
    }

    private static int _cursorDelayedCheckScheduled;

    public static void NotifyRemoteCursorPositionChanged(int ax, int ay, int aw, int ah)
    {
        TriggerImmediateCursorSend(ax, ay, aw, ah);

        if (Interlocked.Exchange(ref _cursorDelayedCheckScheduled, 1) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // Delay curto de 20ms: tempo para o message loop da janela alvo processar WM_SETCURSOR
                    await Task.Delay(20).ConfigureAwait(false);
                    TriggerImmediateCursorSend(ax, ay, aw, ah);

                    // Rechecagem aos 55ms: para navegadores pesados ou aplicativos com debounce
                    await Task.Delay(35).ConfigureAwait(false);
                    TriggerImmediateCursorSend(ax, ay, aw, ah);
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _cursorDelayedCheckScheduled, 0);
                }
            });
        }
    }

    public static void SendCursorPacket(byte[] packet)
    {
        SafeWebSocketConnection? conn;
        lock (SyncRoot)
        {
            conn = _activeConnection;
        }

        if (conn == null || !conn.IsOpen || packet == null || packet.Length < 11)
            return;

        if (AcessoRemotoCursorHelper.TryParsePacket(packet, out var state))
        {
            if (AcessoRemotoCursorHelper.HasMeaningfulChange(_lastSentCursorState, state))
            {
                _lastSentCursorState = state;
                conn.EnqueueLatestCursorPacket(packet);
            }
        }
        else
        {
            conn.EnqueueLatestCursorPacket(packet);
        }
    }

    private static void TriggerImmediateCursorSend(int ax = 0, int ay = 0, int aw = 0, int ah = 0, bool? clientActiveOverride = null)
    {
        SafeWebSocketConnection? conn;
        lock (SyncRoot)
        {
            conn = _activeConnection;
        }

        if (conn == null || !conn.IsOpen)
            return;

        if (aw <= 0 || ah <= 0)
        {
            var capturer = _currentCapturer;
            if (capturer != null)
            {
                (ax, ay, aw, ah) = capturer.GetActiveBounds();
            }
            else
            {
                (ax, ay, aw, ah) = AcessoRemotoScreenCapturer.GetVirtualDesktopBounds();
            }
        }

        bool isClientActive = clientActiveOverride ?? AcessoRemotoClientPriorityMonitor.IsClientActive;
        if (AcessoRemotoCursorHelper.TryGetCurrentState(ax, ay, aw, ah, isClientActive, out var state))
        {
            if (AcessoRemotoCursorHelper.HasMeaningfulChange(_lastSentCursorState, state))
            {
                _lastSentCursorState = state;
                var packet = AcessoRemotoCursorHelper.CreatePacket(state);
                conn.EnqueueLatestCursorPacket(packet);
            }
        }
    }

    static void OnClientPriorityChanged(bool isBlocked)
    {
        SafeWebSocketConnection? conn;
        lock (SyncRoot)
        {
            conn = _activeConnection;
        }

        if (conn != null && conn.IsOpen)
        {
            _ = conn.WriteJsonAsync(new AcessoRemotoMessage
            {
                Type = AcessoRemotoProtocol.TypeTechnicianInputBlocked,
                Blocked = isBlocked,
                Reason = isBlocked ? "client_activity" : null
            }, CancellationToken.None);
        }

        TriggerImmediateCursorSend(clientActiveOverride: isBlocked);
    }

    public static void Start()
    {
        var settings = AppSettingsStore.Load();
        if (settings.RemotoBloqueado)
        {
            Stop();
            lock (SyncRoot)
            {
                _phase = AcessoRemotoConnectionPhase.Stopped;
                _statusText = "Acesso remoto bloqueado nesta máquina pelas configurações.";
            }
            RaiseStateChanged();
            return;
        }

        if (!AcessoRemotoSystemHelper.IsRunningAsSystemHelper)
        {
            RemotoSasCoordinator.SetUserAgentActiveSignal(true);
        }

        lock (SyncRoot)
        {
            if (_workerTask is { IsCompleted: false })
                return;

            _serverUrl = string.IsNullOrWhiteSpace(settings.RemotoServerUrl)
                ? AppSettingsStore.DefaultRemotoServerUrl
                : settings.RemotoServerUrl.Trim();
            _assignedId = AppSettingsStore.EnsureRemotoId(settings);
            _requestedId = _assignedId;
            _unattendedPassword = settings.RemotoUnattendedPassword ?? "";
            _password = _unattendedPassword;

            _serviceCts?.Cancel();
            _serviceCts?.Dispose();
            _serviceCts = new CancellationTokenSource();
            var token = _serviceCts.Token;

            _workerTask = Task.Run(() => RunAgentLoopAsync(token), token);
            _ = Task.Run(SyncWithGlpiAsync);
        }
    }

    static Task SyncWithGlpiIfDueAsync()
    {
        var lastTick = Volatile.Read(ref _lastGlpiSyncSuccessTick);
        if (lastTick > 0 && Environment.TickCount64 - lastTick < 60_000)
            return Task.CompletedTask;

        return SyncWithGlpiAsync();
    }

    public static async Task SyncWithGlpiAsync()
    {
        try
        {
            var settings = AppSettingsStore.Load();
            var mid = 0;
            if (!int.TryParse(settings.GlpiMachineId, out mid) || mid <= 0)
            {
                try
                {
                    var regId = await SistecHub.Modulos.Inventario.InventarioMachineRegistration.EnsureRegisteredAsync().ConfigureAwait(false);
                    if (regId.HasValue && regId.Value > 0)
                    {
                        mid = regId.Value;
                        settings = AppSettingsStore.Load();
                    }
                }
                catch
                {
                    // Ignora se não for possível obter registro no momento
                }
            }

            if (mid > 0)
            {
                var glpiInfo = await SistecHub.Modulos.GLPI.GlpiApiClient.GetMachineRemoteAccessAsync(settings, mid).ConfigureAwait(false);
                if (glpiInfo is not null)
                {
                    Volatile.Write(ref _lastGlpiSyncSuccessTick, Environment.TickCount64);
                    var changed = false;
                    if (!string.IsNullOrWhiteSpace(glpiInfo.RemotoId) && glpiInfo.RemotoId != settings.RemotoId)
                    {
                        settings.RemotoId = glpiInfo.RemotoId;
                        changed = true;
                    }
                    if (!string.IsNullOrWhiteSpace(glpiInfo.HostToken) && glpiInfo.HostToken != settings.RemotoHostToken)
                    {
                        settings.RemotoHostToken = glpiInfo.HostToken;
                        changed = true;
                    }
                    var effectivePwd = glpiInfo.UnattendedEnabled ? glpiInfo.UnattendedPassword : "";
                    if (effectivePwd != settings.RemotoUnattendedPassword)
                    {
                        settings.RemotoUnattendedPassword = effectivePwd;
                        changed = true;
                    }
                    if (changed)
                    {
                        AppSettingsStore.Save(settings);
                        lock (SyncRoot)
                        {
                            _assignedId = settings.RemotoId;
                            _requestedId = settings.RemotoId;
                            _unattendedPassword = settings.RemotoUnattendedPassword;
                            _password = _unattendedPassword;
                        }
                        try
                        {
                            _connectionCycleCts?.Cancel();
                        }
                        catch { }
                        RaiseStateChanged();
                    }
                }
            }
        }
        catch
        {
            // Se offline, mantém credenciais em cache local
        }
    }

    static async Task TryRefreshPasswordFromGlpiWithoutReconnectAsync()
    {
        try
        {
            var settings = AppSettingsStore.Load();
            if (!int.TryParse(settings.GlpiMachineId, out var mid) || mid <= 0)
                return;

            var fetchTask = SistecHub.Modulos.GLPI.GlpiApiClient.GetMachineRemoteAccessAsync(settings, mid);
            var completed = await Task.WhenAny(fetchTask, Task.Delay(2000)).ConfigureAwait(false);
            if (completed != fetchTask)
                return;

            var glpiInfo = await fetchTask.ConfigureAwait(false);
            if (glpiInfo is not null)
            {
                var effectivePwd = glpiInfo.UnattendedEnabled ? (glpiInfo.UnattendedPassword ?? "") : "";
                if (effectivePwd != settings.RemotoUnattendedPassword)
                {
                    settings.RemotoUnattendedPassword = effectivePwd;
                    AppSettingsStore.Save(settings);
                }
                lock (SyncRoot)
                {
                    _unattendedPassword = effectivePwd;
                    _password = effectivePwd;
                }
                RaiseStateChanged();
            }
        }
        catch
        {
            // Ignora falhas de rede durante validação em tempo real
        }
    }

    public static void Stop() => StopInternal(out _, out _, out _);

    public static void StopAndWait(TimeSpan timeout)
    {
        StopInternal(out var conn, out var fileConn, out var worker);
        try
        {
            var tasks = new List<Task>(3);
            if (fileConn is not null)
                tasks.Add(fileConn.CloseQuietlyAsync());
            if (conn is not null)
                tasks.Add(conn.CloseQuietlyAsync());
            if (worker is not null)
                tasks.Add(worker);

            if (tasks.Count > 0)
                Task.WaitAll(tasks.ToArray(), timeout);
        }
        catch
        {
            // Ignora falhas ou timeouts no encerramento.
        }
    }

    static void StopInternal(
        out SafeWebSocketConnection? conn,
        out SafeWebSocketConnection? fileConn,
        out Task? worker)
    {
        if (!AcessoRemotoSystemHelper.IsRunningAsSystemHelper)
        {
            RemotoSasCoordinator.SetUserAgentActiveSignal(false);
        }
        RemotoSasCoordinator.SetRemoteSessionActiveSignal(false);

        CancellationTokenSource? cts;
        CancellationTokenSource? cycleCts;
        lock (SyncRoot)
        {
            conn = _activeConnection;
            fileConn = _activeFileConnection;
            worker = _workerTask;
            cts = _serviceCts;
            cycleCts = _connectionCycleCts;
            _serviceCts = null;
            _connectionCycleCts = null;
            _activeConnection = null;
            _activeFileConnection = null;
            _activeSessionToken = null;
            _isSessionActive = false;
            _isInputBlocked = false;
            _connectedTechnicianName = null;
            _connectedTechnicianAvatar = null;
            _sessionStartTime = null;
            _phase = AcessoRemotoConnectionPhase.Stopped;
            _statusText = AppSettingsStore.Load().RemotoBloqueado
                ? "Acesso remoto bloqueado nesta máquina pelas configurações."
                : "Serviço de acesso remoto parado.";
        }

        AcessoRemotoPromptForm.CloseIfOpen();
        AcessoRemotoChatForm.CloseIfOpen();
        AcessoRemotoInputHandler.BlockUserInput(false);
        ResetSessionTransferAndVideoState();
        _viewerSupportsFileFlowControl = false;
        _viewerSupportsAudio = false;
        TransferFlowController.Reset();

        if (fileConn is not null)
        {
            _ = fileConn.CloseQuietlyAsync();
        }

        if (conn is not null)
        {
            _ = conn.CloseQuietlyAsync();
        }

        try { cycleCts?.Cancel(); } catch { }
        try { cts?.Cancel(); } catch { }
        RaiseStateChanged();
        RaiseSessionEnded();
    }

    public static void Reconnect()
    {
        var settings = AppSettingsStore.Load();
        if (settings.RemotoBloqueado)
        {
            Stop();
            return;
        }

        lock (SyncRoot)
        {
            _serverUrl = string.IsNullOrWhiteSpace(settings.RemotoServerUrl)
                ? AppSettingsStore.DefaultRemotoServerUrl
                : settings.RemotoServerUrl.Trim();

            if (_workerTask is null || _workerTask.IsCompleted)
            {
                Start();
                return;
            }

            try
            {
                _connectionCycleCts?.Cancel();
            }
            catch
            {
                // Ignorado
            }
        }

        _ = Task.Run(SyncWithGlpiAsync);
    }

    public static void SetUnattendedPassword(string password)
    {
        var trimmed = password?.Trim() ?? "";
        lock (SyncRoot)
        {
            _unattendedPassword = trimmed;
            _password = trimmed;
        }

        var settings = AppSettingsStore.Load();
        settings.RemotoUnattendedPassword = trimmed;
        AppSettingsStore.Save(settings);

        AppendSystemChat(string.IsNullOrEmpty(trimmed)
            ? "Senha de acesso não supervisionado removida."
            : "Senha de acesso não supervisionado configurada.");
        Reconnect();
        RaiseStateChanged();
    }

    public static void RegeneratePasswordAndReconnect()
    {
        var pin = GeneratePin();
        SetUnattendedPassword(pin);
    }

    public static void SetCustomPasswordAndReconnect(string newPassword)
    {
        SetUnattendedPassword(newPassword);
    }

    public static void DisconnectActiveSession()
    {
        if (!AcessoRemotoSystemHelper.IsRunningAsSystemHelper)
        {
            AcessoRemotoSystemHelper.TryDisconnectHelperSession();
        }

        SafeWebSocketConnection? conn;
        lock (SyncRoot)
        {
            conn = _activeConnection;
            _connectedTechnicianName = null;
            _connectedTechnicianAvatar = null;
            _sessionStartTime = null;
        }

        RemotoSasCoordinator.SetRemoteSessionActiveSignal(false);
        AcessoRemotoPromptForm.CloseIfOpen();
        AcessoRemotoInputHandler.BlockUserInput(false);
        AppendSystemChat("Sessão encerrada pelo utilizador local.");

        if (conn is not null && conn.IsOpen)
        {
            try
            {
                _ = conn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeSessionEnded,
                    Message = "A sessão remota foi finalizada pelo cliente."
                }, CancellationToken.None);
            }
            catch { }
        }

        Reconnect();
    }

    public static AcessoRemotoStateSnapshot GetSnapshot()
    {
        lock (SyncRoot)
        {
            var hasUnattended = !string.IsNullOrEmpty(_unattendedPassword);
            return new AcessoRemotoStateSnapshot(
                _phase,
                _serverUrl,
                _assignedId,
                FormatId(_assignedId),
                _password,
                _isSessionActive,
                _isInputBlocked,
                _selectedMonitorIndex,
                _fps,
                _quality,
                _statusText,
                _lastError,
                new List<AcessoRemotoMonitorInfo>(_monitors),
                _connectedTechnicianName,
                _connectedTechnicianAvatar,
                _sessionStartTime,
                _unattendedPassword,
                hasUnattended);
        }
    }

    public static IReadOnlyList<AcessoRemotoChatEntry> GetChatHistory()
    {
        lock (SyncRoot)
        {
            return new List<AcessoRemotoChatEntry>(ChatHistory);
        }
    }

    public static async Task<bool> SendChatMessageAsync(string text)
    {
        var trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return false;

        SafeWebSocketConnection? conn;
        lock (SyncRoot)
        {
            conn = _activeConnection;
        }

        if (conn is null || !conn.IsOpen)
            return false;

        var timeStr = DateTime.Now.ToString("HH:mm");
        var senderName = string.IsNullOrWhiteSpace(Environment.UserName) ? "Cliente" : Environment.UserName;

        var msg = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeChatMessage,
            Sender = senderName,
            Text = trimmed,
            Time = timeStr,
        };

        try
        {
            await conn.WriteJsonAsync(msg, CancellationToken.None).ConfigureAwait(false);
            AddChatEntry(new AcessoRemotoChatEntry(
                Sender: "Você",
                Text: trimmed,
                Time: timeStr,
                IsFromTechnician: false,
                IsSystemEvent: false));
            return true;
        }
        catch (Exception ex)
        {
            AppDebugLog.LogException("AcessoRemoto", ex, "Falha ao enviar mensagem de chat");
            return false;
        }
    }

    public static string FormatId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "--- --- ---";
        var clean = id.Trim().Replace(" ", "").Replace("-", "");
        if (clean.Length == 6)
            return $"{clean[..3]} {clean[3..]}";
        if (clean.Length == 8)
            return $"{clean[..4]} {clean[4..]}";
        if (clean.Length == 9)
            return $"{clean[..3]} {clean[3..6]} {clean[6..]}";
        if (clean.Length == 10)
            return $"{clean[..3]} {clean[3..6]} {clean[6..]}";
        return clean;
    }

    static string GeneratePin()
    {
        int n = RandomNumberGenerator.GetInt32(1000, 10000);
        return n.ToString("D4");
    }

    static void UpdateState(
        AcessoRemotoConnectionPhase phase,
        string statusText,
        string? lastError = null,
        bool? sessionActive = null,
        bool? inputBlocked = null)
    {
        lock (SyncRoot)
        {
            _phase = phase;
            _statusText = statusText;
            _lastError = lastError;
            if (sessionActive.HasValue)
            {
                _isSessionActive = sessionActive.Value;
                if (!sessionActive.Value)
                {
                    _connectedTechnicianName = null;
                    _connectedTechnicianAvatar = null;
                    _sessionStartTime = null;
                }
            }
            if (inputBlocked.HasValue)
                _isInputBlocked = inputBlocked.Value;
        }

        if (sessionActive.HasValue)
        {
            RemotoSasCoordinator.SetRemoteSessionActiveSignal(sessionActive.Value);
        }

        RaiseStateChanged();
    }

    static bool _sessionStartedNotified;

    static void RaiseStateChanged()
    {
        try
        {
            StateChanged?.Invoke(null, EventArgs.Empty);
        }
        catch
        {
            // Ignora exceções de assinantes de UI
        }
    }

    static void RaiseSessionStarted(bool startPriorityMonitor = true)
    {
        lock (SyncRoot)
        {
            if (_sessionStartedNotified)
                return;
            _sessionStartedNotified = true;
        }

        if (startPriorityMonitor)
        {
            AcessoRemotoClientPriorityMonitor.Start();
        }

        try
        {
            SessionStarted?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppDebugLog.LogException("AcessoRemoto", ex, "Falha ao disparar SessionStarted");
        }
    }

    static void RaiseSessionEnded()
    {
        lock (SyncRoot)
        {
            if (!_sessionStartedNotified)
                return;
            _sessionStartedNotified = false;
        }

        AcessoRemotoClientPriorityMonitor.Stop();

        try
        {
            SessionEnded?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppDebugLog.LogException("AcessoRemoto", ex, "Falha ao disparar SessionEnded");
        }
    }

    static void AppendSystemChat(string text)
    {
        AddChatEntry(new AcessoRemotoChatEntry(
            Sender: "Sistema",
            Text: text,
            Time: DateTime.Now.ToString("HH:mm"),
            IsFromTechnician: false,
            IsSystemEvent: true));
    }

    static void AddChatEntry(AcessoRemotoChatEntry entry)
    {
        if (AcessoRemotoClipboard.IsAutomatedFileTransferChatMessage(entry.Text))
            return;

        lock (SyncRoot)
        {
            ChatHistory.Add(entry);
            if (ChatHistory.Count > 200)
                ChatHistory.RemoveAt(0);
        }

        try
        {
            ChatMessageAdded?.Invoke(null, entry);
        }
        catch
        {
            // Ignora exceções de assinantes de UI
        }
    }

    static void EnsureClipboardListenerStarted()
    {
        if (AcessoRemotoSystemHelper.IsRunningAsSystemHelper)
            return;

        lock (SyncRoot)
        {
            if (_clipboardMonitorThread is { IsAlive: true })
                return;

            _clipboardMonitorThread = new Thread(() =>
            {
                ClipboardNotificationWindow? listener = null;
                try
                {
                    listener = new ClipboardNotificationWindow(OnLocalHostClipboardChanged);
                    _clipboardAppContext = new ApplicationContext();
                    Application.Run(_clipboardAppContext);
                }
                catch
                {
                    // Ignora falhas na thread de clipboard
                }
                finally
                {
                    listener?.Dispose();
                }
            })
            {
                IsBackground = true,
                Name = "SistecHubHostClipboardMonitor"
            };
            _clipboardMonitorThread.SetApartmentState(ApartmentState.STA);
            _clipboardMonitorThread.Start();
        }
    }

    static void OnLocalHostClipboardChanged()
    {
        SafeWebSocketConnection? conn;
        bool active;
        lock (SyncRoot)
        {
            conn = _activeConnection;
            active = _isSessionActive;
        }

        if (!active || conn is null || !conn.IsOpen)
            return;

        var (text, files) = AcessoRemotoClipboard.ReadLocalClipboard();
        if (files is { Count: > 0 })
        {
            var ads = AcessoRemotoClipboard.BuildClipboardFilesAdvertisement(files);
            if (ads.Count > 0)
            {
                lock (SyncRoot)
                {
                    _hostAdvertisedFiles = ads;
                }

                var wireAds = ads.Select(a => new AcessoRemotoClipboardFileItem
                {
                    Index = a.Index,
                    Name = a.Name,
                    RelativePath = a.RelativePath,
                    Size = a.Size,
                    IsDir = a.IsDir,
                    LastWriteUtcTicks = a.LastWriteUtcTicks
                }).ToList();

                _ = WriteFileOrFallbackJsonAsync(conn, new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeClipboardFilesAdvertisement,
                    ClipboardFiles = wireAds
                }, CancellationToken.None);
            }
        }
        else if (!string.IsNullOrEmpty(text))
        {
            _ = conn.WriteJsonAsync(new AcessoRemotoMessage
            {
                Type = AcessoRemotoProtocol.TypeClipboardText,
                Text = text
            }, CancellationToken.None);
        }
    }

    static async Task<bool> WriteFileOrFallbackJsonAsync(
        SafeWebSocketConnection? fallbackMainConn,
        AcessoRemotoMessage message,
        CancellationToken ct)
    {
        SafeWebSocketConnection? fileConn;
        SafeWebSocketConnection? mainConn;
        lock (SyncRoot)
        {
            fileConn = _activeFileConnection;
            mainConn = fallbackMainConn ?? _activeConnection;
        }

        if (fileConn is { IsOpen: true })
        {
            try
            {
                await fileConn.WriteJsonAsync(message, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                // Fallback transparente para o canal principal se o canal secundário oscilar
            }
        }

        if (mainConn is { IsOpen: true })
        {
            await mainConn.WriteLowPriorityJsonAsync(message, ct).ConfigureAwait(false);
        }
        return false;
    }

    static bool IsFileChannelOpen()
    {
        lock (SyncRoot)
        {
            return _activeFileConnection is { IsOpen: true };
        }
    }

    static async Task<bool> WriteFileOrFallbackBinaryAsync(
        SafeWebSocketConnection? fallbackMainConn,
        ReadOnlyMemory<byte> packet,
        CancellationToken ct)
    {
        SafeWebSocketConnection? fileConn;
        SafeWebSocketConnection? mainConn;
        lock (SyncRoot)
        {
            fileConn = _activeFileConnection;
            mainConn = fallbackMainConn ?? _activeConnection;
        }

        if (fileConn is { IsOpen: true })
        {
            try
            {
                await fileConn.WriteBinaryAsync(packet, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                // Fallback transparente para o canal principal se o canal secundário oscilar
            }
        }

        if (mainConn is { IsOpen: true })
        {
            await mainConn.WriteLowPriorityBinaryAsync(packet, ct).ConfigureAwait(false);
        }
        return false;
    }

    static async Task WriteFileAckAsync(
        SafeWebSocketConnection? fallbackMainConn,
        byte[] ackPacket,
        CancellationToken ct)
    {
        SafeWebSocketConnection? fileConn;
        SafeWebSocketConnection? mainConn;
        lock (SyncRoot)
        {
            fileConn = _activeFileConnection;
            mainConn = fallbackMainConn ?? _activeConnection;
        }

        if (fileConn is { IsOpen: true })
        {
            try
            {
                await fileConn.WriteBinaryAsync(ackPacket, ct).ConfigureAwait(false);
                return;
            }
            catch
            {
                // Fallback transparente para o canal principal
            }
        }

        if (mainConn is { IsOpen: true })
        {
            try
            {
                await mainConn.WriteBinaryAsync(ackPacket, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    static void HandleIncomingFileAck(ReadOnlySpan<byte> packet)
    {
        if (AcessoRemotoProtocol.TryParseBinaryFileAckPacket(
                packet,
                out _,
                out bool userInputActive,
                out long ackedOffset,
                out int rttMs,
                out int baselineRttMs,
                out string transferId))
        {
            TransferFlowController.OnAckReceived(transferId, ackedOffset, rttMs, baselineRttMs, userInputActive);
        }
    }

    static void SendFileAckIfSupported(
        SafeWebSocketConnection fallbackMainConn,
        byte subType,
        long ackedOffset,
        string? transferId,
        CancellationToken ct)
    {
        if (!_viewerSupportsFileFlowControl || string.IsNullOrEmpty(transferId))
            return;

        var ackPkt = AcessoRemotoProtocol.BuildBinaryFileAckPacket(
            subType,
            userInputActive: false,
            ackedOffset: ackedOffset,
            rttMs: 0,
            baselineRttMs: 0,
            transferId: transferId);
        _ = WriteFileAckAsync(fallbackMainConn, ackPkt, ct);
    }

    static bool IsTransferCancelled(string? transferId) =>
        !string.IsNullOrEmpty(transferId) && CancelledTransferIds.ContainsKey(transferId);

    static void MarkTransferCancelled(string? transferId)
    {
        if (string.IsNullOrEmpty(transferId))
            return;

        long now = Environment.TickCount64;
        if (CancelledTransferIds.Count > 512)
        {
            foreach (var kv in CancelledTransferIds)
            {
                if (now - kv.Value > 60_000)
                    CancelledTransferIds.TryRemove(kv.Key, out _);
            }
        }

        CancelledTransferIds[transferId] = now;
    }

    static void HandleIncomingTransferCancel(string? transferId, string? remotePath)
    {
        MarkTransferCancelled(transferId);

        if (!string.IsNullOrEmpty(transferId))
        {
            TransferFlowController.CancelTransfer(transferId);

            if (ActiveOutgoingTransferCts.TryRemove(transferId, out var outgoingCts))
            {
                try { outgoingCts.Cancel(); } catch { }
            }

            if (ActiveIncomingUploadCts.TryRemove(transferId, out var incomingUploadCts))
            {
                try { incomingUploadCts.Cancel(); } catch { }
            }

            if (ActiveClipboardPullStreams.TryRemove(transferId, out var pullStream))
            {
                pullStream.Cancel("Transferência cancelada pelo técnico.", suppressCancelCallback: true);
                pullStream.Dispose();
            }

            string? trackedUploadPathToAbort = null;
            if (ActiveIncomingUploadPaths.TryRemove(transferId, out var trackedUploadPath))
            {
                trackedUploadPathToAbort = trackedUploadPath;
            }

            if (!string.IsNullOrEmpty(trackedUploadPathToAbort) || !string.IsNullOrEmpty(remotePath))
            {
                var trackedCopy = trackedUploadPathToAbort;
                var remoteCopy = remotePath;
                _ = Task.Run(() =>
                {
                    if (!string.IsNullOrEmpty(trackedCopy))
                    {
                        AcessoRemotoFileSystem.AbortActiveUpload(trackedCopy);
                        if (Path.GetFileName(trackedCopy).StartsWith("sistec_extract_", StringComparison.OrdinalIgnoreCase))
                            AcessoRemotoFileSystem.TryDeleteFileQuietly(trackedCopy);
                    }
                    if (!string.IsNullOrEmpty(remoteCopy))
                    {
                        AcessoRemotoFileSystem.AbortActiveUpload(remoteCopy);
                    }
                });
            }
            return;
        }

        if (!string.IsNullOrEmpty(remotePath))
        {
            var remoteCopy = remotePath;
            _ = Task.Run(() => AcessoRemotoFileSystem.AbortActiveUpload(remoteCopy));
        }
    }

    static async Task SendTransferCancelToViewerAsync(SafeWebSocketConnection mainConn, string transferId)
    {
        if (string.IsNullOrEmpty(transferId) || !mainConn.IsOpen)
            return;

        try
        {
            await mainConn.WriteJsonAsync(new AcessoRemotoMessage
            {
                Type = AcessoRemotoProtocol.TypeFsTransferCancel,
                TransferId = transferId
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    static void ResetSessionTransferAndVideoState()
    {
        _videoQualityAuto = true;
        _videoQualityManual = _quality;
        _videoFpsOverride = 0;
        _videoScaleFactorManual = 1.0f;
        _audioEnabledByViewer = true;
        _hostAudioAvailable = true;
        _hostAudioUnavailableReason = null;
        Interlocked.Exchange(ref _forceNextKeyFrame, 0);

        foreach (var kv in ActiveOutgoingTransferCts)
        {
            if (ActiveOutgoingTransferCts.TryRemove(kv.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        foreach (var kv in ActiveIncomingUploadCts)
        {
            if (ActiveIncomingUploadCts.TryRemove(kv.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }
        }

        ActiveIncomingUploadPaths.Clear();
        CancelledTransferIds.Clear();
        AcessoRemotoFileSystem.CloseAllActiveUploads(deletePartialFiles: true);

        foreach (var kv in ActiveClipboardPullStreams)
        {
            if (ActiveClipboardPullStreams.TryRemove(kv.Key, out var ps))
            {
                ps.Cancel("Sessão remota encerrada durante a transferência.", suppressCancelCallback: true);
                ps.Dispose();
            }
        }
    }

    static int ComputeReconnectDelayMs(int attempt)
    {
        int exp = Math.Min(attempt, 5);
        int baseMs = Math.Min(30_000, 1000 << exp);
        return baseMs + Random.Shared.Next(0, 1000);
    }

    static async Task RunAgentLoopAsync(CancellationToken serviceToken)
    {
        using var capturer = new AcessoRemotoScreenCapturer(0, _quality);
        _currentCapturer = capturer;
        lock (SyncRoot)
        {
            _monitors = capturer.RefreshMonitors();
        }
        RaiseStateChanged();

        bool mirroringHelperSession = false;
        int reconnectAttempt = 0;

        while (!serviceToken.IsCancellationRequested)
        {
            var settings = AppSettingsStore.Load();
            if (settings.RemotoBloqueado)
            {
                UpdateState(
                    AcessoRemotoConnectionPhase.Stopped,
                    "Acesso remoto bloqueado nesta máquina pelas configurações.",
                    lastError: null,
                    sessionActive: false,
                    inputBlocked: false);
                break;
            }

            var serverUrl = string.IsNullOrWhiteSpace(settings.RemotoServerUrl)
                ? AppSettingsStore.DefaultRemotoServerUrl
                : settings.RemotoServerUrl.Trim();
            var fixedId = AppSettingsStore.EnsureRemotoId(settings);
            var unattendedPassword = settings.RemotoUnattendedPassword ?? "";
            var hostToken = AppSettingsStore.EnsureRemotoHostToken(settings);

            string currentPassword;
            string requestedId;
            lock (SyncRoot)
            {
                _serverUrl = serverUrl;
                _assignedId = fixedId;
                _requestedId = fixedId;
                _unattendedPassword = unattendedPassword;
                _password = unattendedPassword;
                currentPassword = unattendedPassword;
                requestedId = fixedId;
            }

            using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
            lock (SyncRoot)
            {
                _connectionCycleCts = cycleCts;
            }
            var cycleToken = cycleCts.Token;

            // Se estivermos no aplicativo da sessão do utilizador, solicita ao processo auxiliar (--remoto-system-helper)
            // que ceda a conexão em espera para evitar conflito de ID no servidor relay.
            // Se o helper já estiver com uma sessão ativa em andamento (ex.: técnico conectou no ecrã de login
            // do Windows e acabou de iniciar a sessão do utilizador), mantemos a sessão do helper intacta.
            if (!AcessoRemotoSystemHelper.IsRunningAsSystemHelper)
            {
                bool pipeResponded = AcessoRemotoSystemHelper.TryYieldOrQueryHelperAgent(
                    out bool helperHasActiveSession,
                    out string? helperAssignedId,
                    out string? helperTechName);

                if (pipeResponded && helperHasActiveSession)
                {
                    bool firstMirrorCycle = !mirroringHelperSession;
                    mirroringHelperSession = true;
                    lock (SyncRoot)
                    {
                        if (!string.IsNullOrWhiteSpace(helperAssignedId))
                            _assignedId = helperAssignedId;
                        _connectedTechnicianName = !string.IsNullOrWhiteSpace(helperTechName)
                            ? helperTechName
                            : "Técnico de Suporte";
                        _sessionStartTime ??= DateTimeOffset.Now;
                    }

                    if (firstMirrorCycle)
                    {
                        UpdateState(
                            AcessoRemotoConnectionPhase.SessionActive,
                            "Técnico conectado! Compartilhando tela e controle ativo.",
                            lastError: null,
                            sessionActive: true,
                            inputBlocked: false);
                        RaiseSessionStarted(startPriorityMonitor: false);
                    }
                    else
                    {
                        RemotoSasCoordinator.SetRemoteSessionActiveSignal(true);
                    }

                    if (await DelayOrCancelAsync(2000, cycleToken).ConfigureAwait(false))
                        continue;
                    continue;
                }

                // Se a conexão com o pipe do SystemHelper falhou (ex: timeout de 40ms porque o helper estava
                // ocupado capturando ecrã), aguarda o StandbyAgentCoordinatorLoop do helper observar o sinal
                // UserAgentActive e encerrar a conexão de standby antes de registarmos o mesmo ID no relay.
                if (!pipeResponded)
                {
                    await DelayOrCancelAsync(1200, cycleToken).ConfigureAwait(false);
                    if (cycleToken.IsCancellationRequested)
                        continue;
                }

                if (mirroringHelperSession)
                {
                    mirroringHelperSession = false;
                    UpdateState(
                        AcessoRemotoConnectionPhase.Connecting,
                        "Conectando ao servidor relay...",
                        lastError: null,
                        sessionActive: false,
                        inputBlocked: false);
                    RaiseSessionEnded();
                }
            }

            UpdateState(
                AcessoRemotoConnectionPhase.Connecting,
                $"Conectando ao servidor relay...",
                lastError: null,
                sessionActive: false,
                inputBlocked: false);

            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)
                || (!string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)))
            {
                UpdateState(
                    AcessoRemotoConnectionPhase.Error,
                    "URL do servidor WSS inválida nas configurações.",
                    lastError: $"URL inválida: {serverUrl}",
                    sessionActive: false,
                    inputBlocked: false);

                if ( await DelayOrCancelAsync(3000, serviceToken).ConfigureAwait(false))
                    break;
                continue;
            }

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cycleToken);
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (serviceToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (cycleToken.IsCancellationRequested)
            {
                // Reconexão manual solicitada
                continue;
            }
            catch (Exception ex)
            {
                int retryMs = ComputeReconnectDelayMs(reconnectAttempt++);
                AppDebugLog.Warn("AcessoRemoto", $"Não foi possível conectar ao relay ({ex.Message}). Tentando novamente em {retryMs}ms...");
                UpdateState(
                    AcessoRemotoConnectionPhase.Reconnecting,
                    "Não foi possível conectar ao servidor. A tentar novamente...",
                    lastError: ex.Message,
                    sessionActive: false,
                    inputBlocked: false);

                if (await DelayOrCancelAsync(retryMs, cycleToken).ConfigureAwait(false))
                    continue;
                continue;
            }

            using var safeConn = new SafeWebSocketConnection(ws);

            try
            {
                var regMsg = new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeRegisterHost,
                    Id = requestedId,
                    HostToken = hostToken,
                    Password = string.IsNullOrWhiteSpace(currentPassword) ? null : currentPassword,
                    UnattendedPassword = string.IsNullOrWhiteSpace(currentPassword) ? null : currentPassword,
                };

                await safeConn.WriteJsonAsync(regMsg, cycleToken).ConfigureAwait(false);

                var (msgType, rawBytes) = await safeConn.ReadFullMessageAsync(cycleToken).ConfigureAwait(false);
                if (msgType != WebSocketMessageType.Text || rawBytes.Length == 0)
                {
                    throw new InvalidOperationException("Resposta inesperada do servidor relay durante o registo.");
                }

                var resp = JsonSerializer.Deserialize<AcessoRemotoMessage>(rawBytes);
                if (resp is null || !string.Equals(resp.Type, AcessoRemotoProtocol.TypeHostRegistered, StringComparison.Ordinal))
                {
                    lock (SyncRoot)
                    {
                        _requestedId = "";
                    }
                    var errMsg = resp?.Message ?? "Registo rejeitado pelo servidor.";
                    AppDebugLog.Warn("AcessoRemoto", $"Registo rejeitado pelo servidor: {errMsg}");
                    UpdateState(
                        AcessoRemotoConnectionPhase.Error,
                        $"Registo rejeitado: {errMsg}",
                        lastError: errMsg,
                        sessionActive: false,
                        inputBlocked: false);

                    await safeConn.CloseQuietlyAsync().ConfigureAwait(false);
                    await DelayOrCancelAsync(3000, cycleToken).ConfigureAwait(false);
                    continue;
                }

                lock (SyncRoot)
                {
                    _assignedId = resp.Id ?? "";
                    _requestedId = _assignedId;
                    _activeConnection = safeConn;
                    _monitors = capturer.RefreshMonitors();
                }

                reconnectAttempt = 0;
                AppDebugLog.Info("AcessoRemoto", $"Host registado no relay ({serverUrl}) com ID: {_assignedId}");
                UpdateState(
                    AcessoRemotoConnectionPhase.ConnectedWaiting,
                    "Conectado! Aguardando o técnico conectar...",
                    lastError: null,
                    sessionActive: false,
                    inputBlocked: false);

                // Garante sincronização com o GLPI após a rede estar comprovadamente operacional (ex.: arranque a frio).
                _ = Task.Run(SyncWithGlpiIfDueAsync);

                await HandleActiveAgentAsync(safeConn, capturer, _fps, cycleToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (serviceToken.IsCancellationRequested)
            {
                await safeConn.CloseQuietlyAsync().ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) when (cycleToken.IsCancellationRequested)
            {
                await safeConn.CloseQuietlyAsync().ConfigureAwait(false);
                continue;
            }
            catch (Exception ex)
            {
                AppDebugLog.Warn("AcessoRemoto", $"Conexão com o relay interrompida: {ex.Message}");
            }
            finally
            {
                lock (SyncRoot)
                {
                    if (ReferenceEquals(_activeConnection, safeConn))
                        _activeConnection = null;
                }
                AcessoRemotoInputHandler.BlockUserInput(false);
                await safeConn.CloseQuietlyAsync().ConfigureAwait(false);
            }

            if (serviceToken.IsCancellationRequested)
                break;

            int disconnectRetryMs = ComputeReconnectDelayMs(reconnectAttempt++);
            UpdateState(
                AcessoRemotoConnectionPhase.Reconnecting,
                $"Conexão perdida. Reconectando em {Math.Max(1, disconnectRetryMs / 1000)} segundos...",
                sessionActive: false,
                inputBlocked: false);

            await DelayOrCancelAsync(disconnectRetryMs, cycleToken).ConfigureAwait(false);
        }

        AcessoRemotoInputHandler.BlockUserInput(false);
    }

    static async Task HandleActiveAgentAsync(
        SafeWebSocketConnection safeConn,
        AcessoRemotoScreenCapturer capturer,
        int fps,
        CancellationToken ct)
    {
        CancellationTokenSource? streamCts = null;
        Task? streamTask = null;
        var streamLock = new object();
        using var captureWakeSignal = new SemaphoreSlim(0, 1);

        CancellationTokenSource? audioCts = null;
        Task? audioSendTask = null;
        AcessoRemotoAudioCapturer? audioCapturer = null;
        SemaphoreSlim? audioSendSignal = null;
        Queue<(byte[] Buffer, int Length)>? audioSendQueue = null;
        object? audioQueueLock = null;
        var audioLock = new object();
        const int maxQueuedAudioPackets = 8;

        static void DrainAudioQueue(object queueLock, Queue<(byte[] Buffer, int Length)> queue)
        {
            lock (queueLock)
            {
                while (queue.Count > 0)
                {
                    var (queuedBuf, _) = queue.Dequeue();
                    ArrayPool<byte>.Shared.Return(queuedBuf);
                }
            }
        }

        async Task SendAudioSettingsStatusAsync(bool enabled, bool available, string? reason)
        {
            if (!safeConn.IsOpen)
                return;

            try
            {
                await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeAudioSettingsStatus,
                    AudioEnabled = enabled,
                    AudioAvailable = available,
                    Message = string.IsNullOrWhiteSpace(reason) ? null : reason
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignora falhas de envio de status de áudio durante encerramento/desconexão
            }
        }

        void StartAudioStreaming()
        {
            if (!_viewerSupportsAudio || !_audioEnabledByViewer || !safeConn.IsOpen)
                return;

            bool isActive;
            lock (SyncRoot)
            {
                isActive = _isSessionActive;
            }
            if (!isActive)
                return;

            lock (audioLock)
            {
                if (audioCts is not null)
                    return;

                var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var token = runCts.Token;
                var runQueueLock = new object();
                var runQueue = new Queue<(byte[] Buffer, int Length)>(maxQueuedAudioPackets);
                var runSignal = new SemaphoreSlim(0, 1);

                var runCapturer = new AcessoRemotoAudioCapturer(
                    onRentedPacketReady: (rentedBuf, pktLen) =>
                    {
                        if (token.IsCancellationRequested || !_audioEnabledByViewer || !safeConn.IsOpen)
                        {
                            ArrayPool<byte>.Shared.Return(rentedBuf);
                            return;
                        }

                        lock (runQueueLock)
                        {
                            while (runQueue.Count >= maxQueuedAudioPackets)
                            {
                                var (droppedBuf, _) = runQueue.Dequeue();
                                ArrayPool<byte>.Shared.Return(droppedBuf);
                            }
                            runQueue.Enqueue((rentedBuf, pktLen));
                        }

                        try
                        {
                            if (runSignal.CurrentCount == 0)
                                runSignal.Release();
                        }
                        catch
                        {
                            // Ignora SemaphoreFullException / ObjectDisposedException em encerramento
                        }
                    },
                    onAvailabilityChanged: (available, reason) =>
                    {
                        if (token.IsCancellationRequested)
                            return;

                        _hostAudioAvailable = available;
                        _hostAudioUnavailableReason = reason;
                        if (_viewerSupportsAudio && safeConn.IsOpen)
                        {
                            _ = SendAudioSettingsStatusAsync(_audioEnabledByViewer, available, reason);
                        }
                    },
                    externalToken: token);

                var runSendTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested && safeConn.IsOpen)
                        {
                            await runSignal.WaitAsync(250, token).ConfigureAwait(false);

                            while (!token.IsCancellationRequested && safeConn.IsOpen)
                            {
                                (byte[] Buffer, int Length) item;
                                lock (runQueueLock)
                                {
                                    if (runQueue.Count == 0)
                                        break;
                                    item = runQueue.Dequeue();
                                }

                                try
                                {
                                    await safeConn.WriteBinaryAsync(item.Buffer.AsMemory(0, item.Length), token).ConfigureAwait(false);
                                }
                                finally
                                {
                                    ArrayPool<byte>.Shared.Return(item.Buffer);
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Transmissão de áudio encerrada normalmente
                    }
                    catch (Exception ex)
                    {
                        AppDebugLog.Debug("AcessoRemoto", $"Transmissão de áudio encerrada por erro de envio: {ex.Message}");
                    }
                    finally
                    {
                        DrainAudioQueue(runQueueLock, runQueue);
                    }
                }, token);

                audioCts = runCts;
                audioCapturer = runCapturer;
                audioSendTask = runSendTask;
                audioSendSignal = runSignal;
                audioSendQueue = runQueue;
                audioQueueLock = runQueueLock;
            }
        }

        void StopAudioStreaming()
        {
            CancellationTokenSource? toCancel;
            AcessoRemotoAudioCapturer? toDispose;
            Task? toAwaitTask;
            SemaphoreSlim? toDisposeSignal;
            Queue<(byte[] Buffer, int Length)>? toDrainQueue;
            object? toDrainLock;
            lock (audioLock)
            {
                toCancel = audioCts;
                toDispose = audioCapturer;
                toAwaitTask = audioSendTask;
                toDisposeSignal = audioSendSignal;
                toDrainQueue = audioSendQueue;
                toDrainLock = audioQueueLock;
                audioCts = null;
                audioCapturer = null;
                audioSendTask = null;
                audioSendSignal = null;
                audioSendQueue = null;
                audioQueueLock = null;
            }

            if (toCancel is not null)
            {
                try { toCancel.Cancel(); } catch { }
            }

            if (toDrainLock is not null && toDrainQueue is not null)
            {
                DrainAudioQueue(toDrainLock, toDrainQueue);
            }

            if (toDispose is not null || toAwaitTask is not null || toCancel is not null || toDisposeSignal is not null)
            {
                _ = Task.Run(async () =>
                {
                    if (toDispose is not null)
                    {
                        try { toDispose.Dispose(); } catch { }
                    }

                    bool taskFinished = true;
                    if (toAwaitTask is not null)
                    {
                        try
                        {
                            var completed = await Task.WhenAny(toAwaitTask, Task.Delay(2000)).ConfigureAwait(false);
                            taskFinished = ReferenceEquals(completed, toAwaitTask);
                        }
                        catch
                        {
                            taskFinished = true;
                        }
                    }

                    if (toDrainLock is not null && toDrainQueue is not null)
                    {
                        DrainAudioQueue(toDrainLock, toDrainQueue);
                    }

                    if (taskFinished)
                    {
                        if (toCancel is not null)
                        {
                            try { toCancel.Dispose(); } catch { }
                        }
                        if (toDisposeSignal is not null)
                        {
                            try { toDisposeSignal.Dispose(); } catch { }
                        }
                    }
                });
            }
        }

        void SignalCaptureWake()
        {
            try
            {
                if (captureWakeSignal.CurrentCount == 0)
                    captureWakeSignal.Release();
            }
            catch
            {
                // Ignora SemaphoreFullException / ObjectDisposedException em encerramento
            }
        }

        void StartStreaming()
        {
            EnsureClipboardListenerStarted();
            lock (streamLock)
            {
                if (streamCts is not null)
                    return;

                capturer.ResetFrameDiffCache();
                streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var token = streamCts.Token;

                streamTask = Task.Run(async () =>
                {
                    double lastSendMs = 0;
                    bool firstFrameSent = false;
                    bool highResTimerActive = false;

                    AppDebugLog.Info("AcessoRemoto", $"Transmissão de vídeo iniciada ({fps} FPS)");
                    try
                    {
                        while (!token.IsCancellationRequested && safeConn.IsOpen)
                        {
                            int targetFps = _videoFpsOverride > 0
                                ? Math.Clamp(_videoFpsOverride, 10, 60)
                                : Math.Clamp(fps, 10, 60);
                            double intervalMs = 1000.0 / targetFps;

                            if (OperatingSystem.IsWindows())
                            {
                                if (targetFps > 30 && !highResTimerActive)
                                {
                                    try { timeBeginPeriod(1); highResTimerActive = true; } catch { }
                                }
                                else if (targetFps <= 30 && highResTimerActive)
                                {
                                    try { timeEndPeriod(1); } catch { }
                                    highResTimerActive = false;
                                }
                            }

                            long frameStartTick = Stopwatch.GetTimestamp();
                            int effectiveQuality;
                            float scaleFactor;
                            if (_videoQualityAuto)
                            {
                                bool fileTransferActive = (Environment.TickCount64 - Volatile.Read(ref _lastFileActivityTick)) < 600;
                                bool congested = fileTransferActive || lastSendMs > 45;
                                effectiveQuality = (fileTransferActive || lastSendMs > 25)
                                    ? Math.Min(_quality, 52)
                                    : _quality;
                                scaleFactor = congested ? 0.75f : 1.0f;
                            }
                            else
                            {
                                effectiveQuality = Math.Clamp(_videoQualityManual, 10, 100);
                                scaleFactor = Math.Clamp(_videoScaleFactorManual, 0.50f, 1.0f);
                            }
                            capturer.SetQuality(effectiveQuality);

                            byte[]? rentedBufferToReturn = null;
                            ArraySegment<byte> frameSegment = default;
                            byte[]? helperCursorPacket = null;
                            bool forceKeyFrame = !firstFrameSent || Interlocked.Exchange(ref _forceNextKeyFrame, 0) != 0;

                            try
                            {
                                bool captured = false;
                                bool useHelperPipe = !AcessoRemotoSystemHelper.IsRunningAsSystemHelper
                                    && AcessoRemotoScreenCapturer.IsInputDesktopSecure();

                                if (useHelperPipe
                                    && AcessoRemotoSystemHelper.TryCaptureFrameViaHelperPooled(
                                        capturer.SelectedMonitor,
                                        effectiveQuality,
                                        out _,
                                        out _,
                                        out _,
                                        out _,
                                        out frameSegment,
                                        out helperCursorPacket,
                                        out bool isStaticUnchanged,
                                        forceKeyFrame: forceKeyFrame,
                                        scaleFactor: scaleFactor))
                                {
                                    rentedBufferToReturn = frameSegment.Array;
                                    captured = !isStaticUnchanged && frameSegment.Count > 0;
                                }
                                else
                                {
                                    captured = capturer.TryCaptureFrame(
                                        out frameSegment,
                                        out _,
                                        out _,
                                        out bool directStaticUnchanged,
                                        forceKeyFrame: forceKeyFrame,
                                        allowTiles: _viewerSupportsTiles,
                                        scaleFactor: scaleFactor);

                                    if (!captured
                                        && !directStaticUnchanged
                                        && !AcessoRemotoSystemHelper.IsRunningAsSystemHelper
                                        && AcessoRemotoSystemHelper.TryCaptureFrameViaHelperPooled(
                                            capturer.SelectedMonitor,
                                            effectiveQuality,
                                            out _,
                                            out _,
                                            out _,
                                            out _,
                                            out frameSegment,
                                            out helperCursorPacket,
                                            out bool helperStatic,
                                            forceKeyFrame: forceKeyFrame,
                                            scaleFactor: scaleFactor))
                                    {
                                        rentedBufferToReturn = frameSegment.Array;
                                        captured = !helperStatic && frameSegment.Count > 0;
                                    }
                                }

                                if (captured && frameSegment.Count > 0)
                                {
                                    long sendStartTick = Stopwatch.GetTimestamp();
                                    await safeConn.WriteBinaryAsync(frameSegment.AsMemory(), token).ConfigureAwait(false);
                                    lastSendMs = Stopwatch.GetElapsedTime(sendStartTick).TotalMilliseconds;
                                    firstFrameSent = true;
                                }
                                else
                                {
                                    lastSendMs = 0;
                                }
                            }
                            finally
                            {
                                if (rentedBufferToReturn is not null)
                                    ArrayPool<byte>.Shared.Return(rentedBufferToReturn);
                            }

                            if (helperCursorPacket != null && helperCursorPacket.Length >= 11)
                            {
                                if (AcessoRemotoClientPriorityMonitor.IsClientActive)
                                    helperCursorPacket[1] |= 2;
                                else
                                    helperCursorPacket[1] = (byte)(helperCursorPacket[1] & ~2);

                                SendCursorPacket(helperCursorPacket);
                            }
                            else
                            {
                                try
                                {
                                    var (ax, ay, aw, ah) = capturer.GetActiveBounds();
                                    bool isClientActive = AcessoRemotoClientPriorityMonitor.IsClientActive;
                                    if (AcessoRemotoCursorHelper.TryGetCurrentState(ax, ay, aw, ah, isClientActive, out var cursorState))
                                    {
                                        if (AcessoRemotoCursorHelper.HasMeaningfulChange(_lastSentCursorState, cursorState))
                                        {
                                            _lastSentCursorState = cursorState;
                                            var cursorPacket = AcessoRemotoCursorHelper.CreatePacket(cursorState);
                                            safeConn.EnqueueLatestCursorPacket(cursorPacket);
                                        }
                                    }
                                }
                                catch
                                {
                                    // Ignora falhas de leitura de cursor para manter streaming contínuo
                                }
                            }

                            double totalElapsedMs = Stopwatch.GetElapsedTime(frameStartTick).TotalMilliseconds;
                            int waitMs = Math.Max(0, (int)Math.Floor(intervalMs - totalElapsedMs));
                            if (_videoQualityAuto && _videoFpsOverride <= 0 && lastSendMs > 25)
                            {
                                // No modo automático, se o socket de vídeo sentiu contenção na rede,
                                // aguarda a drenagem do buffer TCP antes de capturar o próximo quadro para zerar o atraso visual.
                                waitMs = Math.Max(waitMs, Math.Clamp((int)(lastSendMs / 2), 12, 40));
                            }

                            if (waitMs > 0)
                            {
                                await captureWakeSignal.WaitAsync(waitMs, token).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Transmissão encerrada normalmente
                    }
                    catch (Exception ex)
                    {
                        AppDebugLog.Debug("AcessoRemoto", $"Transmissão encerrada por erro de envio: {ex.Message}");
                    }
                    finally
                    {
                        if (highResTimerActive && OperatingSystem.IsWindows())
                        {
                            try { timeEndPeriod(1); } catch { }
                        }
                        capturer.SetQuality(_quality);
                        AppDebugLog.Info("AcessoRemoto", "Transmissão de vídeo pausada.");
                    }
                }, token);
            }
        }

        void StopStreaming()
        {
            StopAudioStreaming();

            CancellationTokenSource? toCancel;
            lock (streamLock)
            {
                toCancel = streamCts;
                streamCts = null;
                streamTask = null;
            }

            if (toCancel is not null)
            {
                try { toCancel.Cancel(); } catch { }
                toCancel.Dispose();
            }
        }

        CancellationTokenSource? fileChannelCts = null;
        Task? fileChannelTask = null;
        var fileChannelLock = new object();

        var fileOpsChannel = Channel.CreateBounded<(AcessoRemotoMessage? Msg, byte[]? RentedBinaryPacket, int BinaryLength)>(new BoundedChannelOptions(96)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        // Fila intermediária não-bloqueante exclusiva para fallback no canal principal:
        // garante que o loop de leitura do WebSocket principal (OpPing/OpInput) NUNCA trave
        // por backpressure da fila de escrita em disco.
        var mainFallbackFileOpsChannel = Channel.CreateUnbounded<(AcessoRemotoMessage? Msg, byte[]? RentedBinaryPacket, int BinaryLength)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        void DispatchDirectoryListing(string? requestedPath, CancellationToken opToken)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (!safeConn.IsOpen || opToken.IsCancellationRequested)
                        return;

                    var (entries, drives, resolvedPath, err) = AcessoRemotoFileSystem.ListDirectory(requestedPath);
                    await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                    {
                        Type = AcessoRemotoProtocol.TypeFsListRes,
                        Path = resolvedPath,
                        Drives = drives,
                        Entries = entries,
                        Message = err,
                    }, opToken).ConfigureAwait(false);
                }
                catch
                {
                }
            }, opToken);
        }

        const int MaxMainFallbackQueuedBinaryChunks = 64;
        int mainFallbackQueuedBinaryChunks = 0;
        int mainFallbackQueuedBulkJsonChunks = 0;

        static bool IsBulkJsonFileOp(AcessoRemotoMessage? msg) =>
            msg is not null && (msg.Type == AcessoRemotoProtocol.TypeFsUploadChunk || msg.Type == AcessoRemotoProtocol.TypeClipboardFileChunk);

        var mainFallbackBridgeTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in mainFallbackFileOpsChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (item.RentedBinaryPacket is not null)
                        Interlocked.Decrement(ref mainFallbackQueuedBinaryChunks);
                    else if (IsBulkJsonFileOp(item.Msg))
                        Interlocked.Decrement(ref mainFallbackQueuedBulkJsonChunks);

                    bool forwarded = false;
                    try
                    {
                        await fileOpsChannel.Writer.WriteAsync(item, ct).ConfigureAwait(false);
                        forwarded = true;
                    }
                    finally
                    {
                        if (!forwarded && item.RentedBinaryPacket is not null)
                        {
                            ArrayPool<byte>.Shared.Return(item.RentedBinaryPacket);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                while (mainFallbackFileOpsChannel.Reader.TryRead(out var leftover))
                {
                    if (leftover.RentedBinaryPacket is not null)
                    {
                        Interlocked.Decrement(ref mainFallbackQueuedBinaryChunks);
                        ArrayPool<byte>.Shared.Return(leftover.RentedBinaryPacket);
                    }
                    else if (IsBulkJsonFileOp(leftover.Msg))
                    {
                        Interlocked.Decrement(ref mainFallbackQueuedBulkJsonChunks);
                    }
                }
            }
        }, ct);

        async Task ProcessUploadChunkAsync(
            string remotePath,
            string? transferId,
            long offset,
            long totalSize,
            ReadOnlyMemory<byte> chunkBytes,
            bool isLast,
            bool autoExtract,
            bool suppressList,
            CancellationToken opToken)
        {
            if (string.IsNullOrEmpty(remotePath) || IsTransferCancelled(transferId))
                return;

            CancellationTokenSource? uploadCts = null;
            CancellationTokenSource? linkedUploadCts = null;
            CancellationToken writeToken = opToken;
            if (!string.IsNullOrEmpty(transferId))
            {
                uploadCts = ActiveIncomingUploadCts.GetOrAdd(transferId, _ => new CancellationTokenSource());
                if (IsTransferCancelled(transferId))
                {
                    ActiveIncomingUploadCts.TryRemove(transferId, out _);
                    try { uploadCts.Cancel(); } catch { }
                    return;
                }
                linkedUploadCts = CancellationTokenSource.CreateLinkedTokenSource(opToken, uploadCts.Token);
                writeToken = linkedUploadCts.Token;
            }

            try
            {
                if (autoExtract)
                {
                    var rawId = string.IsNullOrWhiteSpace(transferId)
                        ? Path.GetFileName(remotePath.TrimEnd('\\', '/'))
                        : transferId;
                    var safeId = new string(rawId.Where(char.IsLetterOrDigit).ToArray());
                    if (string.IsNullOrWhiteSpace(safeId))
                        safeId = "folder";

                    var tempZipPath = Path.Combine(Path.GetTempPath(), $"sistec_extract_{safeId}.zip");
                    if (!string.IsNullOrEmpty(transferId))
                        ActiveIncomingUploadPaths[transferId] = tempZipPath;

                    try
                    {
                        await AcessoRemotoFileSystem.WriteFileChunkAsync(tempZipPath, offset, chunkBytes, isLast, totalSize, writeToken).ConfigureAwait(false);

                        if (writeToken.IsCancellationRequested || IsTransferCancelled(transferId))
                        {
                            AcessoRemotoFileSystem.AbortActiveUpload(tempZipPath);
                            AcessoRemotoFileSystem.TryDeleteFileQuietly(tempZipPath);
                            if (!string.IsNullOrEmpty(transferId))
                            {
                                ActiveIncomingUploadPaths.TryRemove(transferId, out _);
                                ActiveIncomingUploadCts.TryRemove(transferId, out _);
                            }
                            return;
                        }

                        if (isLast)
                        {
                            if (!string.IsNullOrEmpty(transferId))
                            {
                                ActiveIncomingUploadPaths.TryRemove(transferId, out _);
                                ActiveIncomingUploadCts.TryRemove(transferId, out _);
                            }

                            var targetRemotePath = remotePath;
                            bool shouldList = !suppressList;
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    AcessoRemotoFileSystem.ExtractZipSafe(tempZipPath, targetRemotePath);
                                    if (shouldList && safeConn.IsOpen && !opToken.IsCancellationRequested)
                                    {
                                        var resolvedTarget = AcessoRemotoFileSystem.ResolvePath(targetRemotePath);
                                        var dir = Path.GetDirectoryName(resolvedTarget) ?? "";
                                        var (entries, drives, resolvedDir, _) = AcessoRemotoFileSystem.ListDirectory(dir);
                                        await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                                        {
                                            Type = AcessoRemotoProtocol.TypeFsListRes,
                                            Path = resolvedDir,
                                            Drives = drives,
                                            Entries = entries,
                                        }, opToken).ConfigureAwait(false);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    AppDebugLog.Warn("AcessoRemoto", $"Falha ao extrair pasta recebida em {targetRemotePath}: {ex.Message}");
                                }
                                finally
                                {
                                    AcessoRemotoFileSystem.AbortActiveUpload(tempZipPath);
                                    AcessoRemotoFileSystem.TryDeleteFileQuietly(tempZipPath);
                                }
                            }, opToken);
                        }
                    }
                    catch
                    {
                        if (!string.IsNullOrEmpty(transferId))
                        {
                            ActiveIncomingUploadPaths.TryRemove(transferId, out _);
                            ActiveIncomingUploadCts.TryRemove(transferId, out _);
                        }
                        AcessoRemotoFileSystem.AbortActiveUpload(tempZipPath);
                        AcessoRemotoFileSystem.TryDeleteFileQuietly(tempZipPath);
                        throw;
                    }
                }
                else
                {
                    if (!string.IsNullOrEmpty(transferId))
                        ActiveIncomingUploadPaths[transferId] = remotePath;

                    try
                    {
                        await AcessoRemotoFileSystem.WriteFileChunkAsync(remotePath, offset, chunkBytes, isLast, totalSize, writeToken).ConfigureAwait(false);

                        if (writeToken.IsCancellationRequested || IsTransferCancelled(transferId))
                        {
                            AcessoRemotoFileSystem.AbortActiveUpload(remotePath);
                            if (!string.IsNullOrEmpty(transferId))
                            {
                                ActiveIncomingUploadPaths.TryRemove(transferId, out _);
                                ActiveIncomingUploadCts.TryRemove(transferId, out _);
                            }
                            return;
                        }

                        if (isLast && !string.IsNullOrEmpty(transferId))
                        {
                            ActiveIncomingUploadPaths.TryRemove(transferId, out _);
                            ActiveIncomingUploadCts.TryRemove(transferId, out _);
                        }
                    }
                    catch
                    {
                        if (!string.IsNullOrEmpty(transferId))
                        {
                            ActiveIncomingUploadPaths.TryRemove(transferId, out _);
                            ActiveIncomingUploadCts.TryRemove(transferId, out _);
                        }
                        AcessoRemotoFileSystem.AbortActiveUpload(remotePath);
                        throw;
                    }
                }

                SendFileAckIfSupported(
                    safeConn,
                    AcessoRemotoProtocol.FileSubTypeUpload,
                    offset + chunkBytes.Length,
                    transferId,
                    opToken);

                if (!autoExtract && isLast && !suppressList)
                {
                    var resolvedTarget = AcessoRemotoFileSystem.ResolvePath(remotePath);
                    var dir = Path.GetDirectoryName(resolvedTarget) ?? "";
                    DispatchDirectoryListing(dir, opToken);
                }
            }
            catch
            {
                // Ignora falha de chunk individual ou cancelamento
            }
            finally
            {
                linkedUploadCts?.Dispose();
            }
        }

        async Task ProcessBinaryFileChunkAsync(byte[] packet, int packetLength, CancellationToken opToken)
        {
            Volatile.Write(ref _lastFileActivityTick, Environment.TickCount64);
            if (!AcessoRemotoProtocol.TryParseBinaryFileChunkPacketSlice(
                    packet.AsSpan(0, packetLength),
                    out byte subType,
                    out bool isLast,
                    out bool suppressList,
                    out bool autoExtract,
                    out long offset,
                    out long totalSize,
                    out _,
                    out string transferId,
                    out string pathOrName,
                    out int payloadOffset,
                    out int payloadLength))
            {
                return;
            }

            if (IsTransferCancelled(transferId))
                return;

            if (subType == AcessoRemotoProtocol.FileSubTypeUpload)
            {
                await ProcessUploadChunkAsync(
                    pathOrName,
                    transferId,
                    offset,
                    totalSize,
                    payloadLength > 0 ? new ReadOnlyMemory<byte>(packet, payloadOffset, payloadLength) : ReadOnlyMemory<byte>.Empty,
                    isLast,
                    autoExtract,
                    suppressList,
                    opToken).ConfigureAwait(false);
            }
            else if (subType == AcessoRemotoProtocol.FileSubTypeClipboard)
            {
                if (!string.IsNullOrEmpty(transferId))
                {
                    if (ActiveClipboardPullStreams.TryGetValue(transferId, out var pullStream))
                    {
                        var payloadMem = payloadLength > 0
                            ? new ReadOnlyMemory<byte>(packet, payloadOffset, payloadLength)
                            : ReadOnlyMemory<byte>.Empty;
                        bool pushed = await pullStream.PushChunkAsync(payloadMem, offset + payloadLength, isLast, opToken).ConfigureAwait(false);
                        if (isLast || !pushed)
                        {
                            ActiveClipboardPullStreams.TryRemove(transferId, out _);
                        }
                    }
                    else if (!isLast && !IsTransferCancelled(transferId))
                    {
                        // Stream órfão/já encerrado: avisa o Viewer uma única vez para parar de transmitir
                        MarkTransferCancelled(transferId);
                        _ = SendTransferCancelToViewerAsync(safeConn, transferId);
                    }
                }
            }
        }

        async Task ProcessFileOperationItemAsync(AcessoRemotoMessage msg, CancellationToken opToken)
        {
            Volatile.Write(ref _lastFileActivityTick, Environment.TickCount64);
            switch (msg.Type)
            {
                case AcessoRemotoProtocol.TypeClipboardFilesAdvertisement:
                {
                    if (msg.ClipboardFiles is { Count: > 0 } filesAd)
                    {
                        AcessoRemotoClipboard.ApplyRemoteFilesToLocalClipboard(
                            filesAd,
                            fileIdx => OpenPullStreamFromViewer(safeConn, filesAd, fileIdx, opToken));
                    }
                    break;
                }

                case AcessoRemotoProtocol.TypeClipboardFileRequest:
                {
                    int reqIndex = msg.FileIndex ?? -1;
                    string transferId = msg.TransferId ?? "";
                    if (reqIndex >= 0 && !string.IsNullOrEmpty(transferId))
                    {
                        _ = Task.Run(() => HandleClipboardFileRequestAsync(safeConn, reqIndex, transferId, opToken), opToken);
                    }
                    break;
                }

                case AcessoRemotoProtocol.TypeClipboardFileChunk:
                {
                    string transferId = msg.TransferId ?? "";
                    if (!string.IsNullOrEmpty(transferId) && !IsTransferCancelled(transferId))
                    {
                        if (ActiveClipboardPullStreams.TryGetValue(transferId, out var pullStream))
                        {
                            bool isLast = msg.IsLast == true;
                            if (!string.IsNullOrEmpty(msg.Message))
                            {
                                pullStream.PushChunk(Array.Empty<byte>(), isLast: true, msg.Message);
                                ActiveClipboardPullStreams.TryRemove(transferId, out _);
                                break;
                            }

                            byte[] bytes = !string.IsNullOrEmpty(msg.ChunkB64)
                                ? Convert.FromBase64String(msg.ChunkB64)
                                : Array.Empty<byte>();
                            bool pushed = await pullStream.PushChunkAsync(bytes, (msg.Offset ?? 0) + bytes.Length, isLast, opToken).ConfigureAwait(false);
                            if (isLast || !pushed)
                            {
                                ActiveClipboardPullStreams.TryRemove(transferId, out _);
                            }
                        }
                        else if (msg.IsLast != true)
                        {
                            MarkTransferCancelled(transferId);
                            _ = SendTransferCancelToViewerAsync(safeConn, transferId);
                        }
                    }
                    break;
                }

                case AcessoRemotoProtocol.TypeFsTransferCancel:
                {
                    HandleIncomingTransferCancel(msg.TransferId, msg.RemotePath ?? msg.Path);
                    break;
                }

                case AcessoRemotoProtocol.TypeFsList:
                {
                    DispatchDirectoryListing(msg.Path, opToken);
                    break;
                }

                case AcessoRemotoProtocol.TypeFsDownloadStart:
                {
                    var remotePath = msg.RemotePath ?? "";
                    var transferId = msg.TransferId ?? "";
                    _ = Task.Run(() => HandleFileDownloadAsync(safeConn, remotePath, transferId, opToken), opToken);
                    break;
                }

                case AcessoRemotoProtocol.TypeFsUploadChunk:
                {
                    if (IsTransferCancelled(msg.TransferId))
                        break;

                    if (!string.IsNullOrEmpty(msg.RemotePath) && msg.ChunkB64 is not null)
                    {
                        var chunkBytes = msg.ChunkB64.Length > 0
                            ? Convert.FromBase64String(msg.ChunkB64)
                            : Array.Empty<byte>();
                        await ProcessUploadChunkAsync(
                            msg.RemotePath,
                            msg.TransferId,
                            msg.Offset ?? 0,
                            msg.TotalSize ?? -1,
                            chunkBytes,
                            isLast: msg.IsLast == true,
                            autoExtract: msg.AutoExtract == true,
                            suppressList: msg.SuppressList == true,
                            opToken).ConfigureAwait(false);
                    }
                    break;
                }

                case AcessoRemotoProtocol.TypeFsDelete:
                {
                    if (!string.IsNullOrEmpty(msg.Path))
                    {
                        var resolvedTarget = AcessoRemotoFileSystem.ResolvePath(msg.Path);
                        try { AcessoRemotoFileSystem.DeleteFileOrDir(resolvedTarget); } catch { }
                        if (msg.SuppressList != true)
                        {
                            var dir = Path.GetDirectoryName(resolvedTarget) ?? "";
                            DispatchDirectoryListing(dir, opToken);
                        }
                    }
                    break;
                }

                case AcessoRemotoProtocol.TypeFsMkdir:
                {
                    if (!string.IsNullOrEmpty(msg.Path))
                    {
                        var resolvedTarget = AcessoRemotoFileSystem.ResolvePath(msg.Path);
                        try { AcessoRemotoFileSystem.CreateDirectory(resolvedTarget); } catch { }
                        if (msg.SuppressList != true)
                        {
                            var dir = Path.GetDirectoryName(resolvedTarget) ?? "";
                            DispatchDirectoryListing(dir, opToken);
                        }
                    }
                    break;
                }
            }
        }

        var fileOpsConsumerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in fileOpsChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        bool active;
                        lock (SyncRoot)
                        {
                            active = _isSessionActive;
                        }
                        if (!active)
                            continue;

                        if (item.RentedBinaryPacket is not null)
                        {
                            await ProcessBinaryFileChunkAsync(item.RentedBinaryPacket, item.BinaryLength, ct).ConfigureAwait(false);
                        }
                        else if (item.Msg is not null)
                        {
                            await ProcessFileOperationItemAsync(item.Msg, ct).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (item.RentedBinaryPacket is not null)
                        {
                            ArrayPool<byte>.Shared.Return(item.RentedBinaryPacket);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                while (fileOpsChannel.Reader.TryRead(out var leftover))
                {
                    if (leftover.RentedBinaryPacket is not null)
                        ArrayPool<byte>.Shared.Return(leftover.RentedBinaryPacket);
                }
            }
        }, ct);

        void StartFileChannel()
        {
            lock (fileChannelLock)
            {
                if (fileChannelCts is not null)
                {
                    bool hasOpenFileConn;
                    lock (SyncRoot)
                    {
                        hasOpenFileConn = _activeFileConnection is { IsOpen: true };
                    }
                    if (hasOpenFileConn)
                        return;

                    try { fileChannelCts.Cancel(); } catch { }
                    fileChannelCts.Dispose();
                    fileChannelCts = null;
                    fileChannelTask = null;
                }

                fileChannelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var token = fileChannelCts.Token;

                fileChannelTask = Task.Run(async () =>
                {
                    while (!token.IsCancellationRequested && safeConn.IsOpen)
                    {
                        bool wasRegistered = false;
                        string serverUrl;
                        string assignedId;
                        string unattendedPwd;
                        string? sessionToken;
                        lock (SyncRoot)
                        {
                            serverUrl = _serverUrl;
                            assignedId = _assignedId;
                            unattendedPwd = _unattendedPassword;
                            sessionToken = _activeSessionToken;
                        }

                        if (string.IsNullOrWhiteSpace(assignedId) ||
                            !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
                        {
                            if (await DelayOrCancelAsync(1000, token).ConfigureAwait(false))
                                break;
                            continue;
                        }

                        var settings = AppSettingsStore.Load();
                        var hostToken = AppSettingsStore.EnsureRemotoHostToken(settings);

                        var fileUri = AcessoRemotoProtocol.BuildFileChannelUri(uri);
                        ClientWebSocket? wsFile = null;

                        try
                        {
                            wsFile = await ConnectDedicatedFileSocketAsync(fileUri, uri, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            wsFile?.Dispose();
                            break;
                        }
                        catch
                        {
                            wsFile?.Dispose();
                            if (await DelayOrCancelAsync(2000, token).ConfigureAwait(false))
                                break;
                            continue;
                        }

                        using var fileSafeConn = new SafeWebSocketConnection(wsFile, AcessoRemotoProtocol.DedicatedWebSocketBufferSize);
                        try
                        {
                            var regFileMsg = new AcessoRemotoMessage
                            {
                                Type = AcessoRemotoProtocol.TypeRegisterHostFile,
                                Id = assignedId,
                                HostToken = hostToken,
                                SessionToken = string.IsNullOrWhiteSpace(sessionToken) ? null : sessionToken,
                                Password = string.IsNullOrWhiteSpace(unattendedPwd) ? null : unattendedPwd,
                                UnattendedPassword = string.IsNullOrWhiteSpace(unattendedPwd) ? null : unattendedPwd,
                            };

                            await fileSafeConn.WriteJsonAsync(regFileMsg, token).ConfigureAwait(false);

                            var (respType, respBytes) = await fileSafeConn.ReadFullMessageAsync(token).ConfigureAwait(false);
                            if (respType != WebSocketMessageType.Text || respBytes.Length == 0)
                            {
                                await fileSafeConn.CloseQuietlyAsync().ConfigureAwait(false);
                                if (await DelayOrCancelAsync(2000, token).ConfigureAwait(false))
                                    break;
                                continue;
                            }

                            var resp = JsonSerializer.Deserialize<AcessoRemotoMessage>(respBytes);
                            if (resp is null || !string.Equals(resp.Type, AcessoRemotoProtocol.TypeHostFileRegistered, StringComparison.Ordinal))
                            {
                                await fileSafeConn.CloseQuietlyAsync().ConfigureAwait(false);
                                if (await DelayOrCancelAsync(3000, token).ConfigureAwait(false))
                                    break;
                                continue;
                            }

                            wasRegistered = true;
                            lock (SyncRoot)
                            {
                                _activeFileConnection = fileSafeConn;
                            }

                            AppDebugLog.Info("AcessoRemoto", $"Canal secundário de arquivos do Host conectado (ID: {assignedId})");

                            while (!token.IsCancellationRequested && fileSafeConn.IsOpen && safeConn.IsOpen)
                            {
                                var (msgType, data) = await fileSafeConn.ReadFullMessageMemoryAsync(token).ConfigureAwait(false);
                                if (msgType == WebSocketMessageType.Close)
                                    break;

                                if (msgType == WebSocketMessageType.Binary && data.Length > 0)
                                {
                                    bool isSessionActive;
                                    lock (SyncRoot)
                                    {
                                        isSessionActive = _isSessionActive;
                                    }
                                    if (!isSessionActive)
                                        continue;

                                    if (data.Span[0] == AcessoRemotoProtocol.OpFileAck)
                                    {
                                        HandleIncomingFileAck(data.Span);
                                    }
                                    else if (data.Span[0] == AcessoRemotoProtocol.OpFileChunk)
                                    {
                                        if (AcessoRemotoProtocol.TryPeekBinaryFileChunkTransferId(data.Span, out var peekTid) &&
                                            IsTransferCancelled(peekTid))
                                        {
                                            continue;
                                        }

                                        int pktLen = data.Length;
                                        byte[] rented = ArrayPool<byte>.Shared.Rent(pktLen);
                                        data.Span.CopyTo(rented);
                                        bool queued = false;
                                        try
                                        {
                                            await fileOpsChannel.Writer.WriteAsync((null, rented, pktLen), token).ConfigureAwait(false);
                                            queued = true;
                                        }
                                        finally
                                        {
                                            if (!queued)
                                                ArrayPool<byte>.Shared.Return(rented);
                                        }
                                    }
                                    continue;
                                }

                                if (msgType == WebSocketMessageType.Text && data.Length > 0)
                                {
                                    AcessoRemotoMessage? fMsg;
                                    try
                                    {
                                        fMsg = JsonSerializer.Deserialize<AcessoRemotoMessage>(data.Span);
                                    }
                                    catch
                                    {
                                        continue;
                                    }

                                    if (fMsg is null || string.IsNullOrEmpty(fMsg.Type))
                                        continue;

                                    bool isSessionActive;
                                    lock (SyncRoot)
                                    {
                                        isSessionActive = _isSessionActive;
                                    }
                                    if (!isSessionActive)
                                        continue;

                                    // Cancelamento e listagem de diretório nunca entram na fila de escrita de chunks para resposta instantânea.
                                    if (string.Equals(fMsg.Type, AcessoRemotoProtocol.TypeFsTransferCancel, StringComparison.Ordinal))
                                    {
                                        HandleIncomingTransferCancel(fMsg.TransferId, fMsg.RemotePath ?? fMsg.Path);
                                        continue;
                                    }

                                    if (string.Equals(fMsg.Type, AcessoRemotoProtocol.TypeFsList, StringComparison.Ordinal))
                                    {
                                        DispatchDirectoryListing(fMsg.Path, ct);
                                        continue;
                                    }

                                    if ((string.Equals(fMsg.Type, AcessoRemotoProtocol.TypeFsUploadChunk, StringComparison.Ordinal) ||
                                         string.Equals(fMsg.Type, AcessoRemotoProtocol.TypeClipboardFileChunk, StringComparison.Ordinal)) &&
                                        IsTransferCancelled(fMsg.TransferId))
                                    {
                                        continue;
                                    }

                                    await fileOpsChannel.Writer.WriteAsync((fMsg, null, 0), token).ConfigureAwait(false);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            await fileSafeConn.CloseQuietlyAsync().ConfigureAwait(false);
                            break;
                        }
                        catch (Exception ex)
                        {
                            AppDebugLog.Debug("AcessoRemoto", $"Canal secundário de arquivos desconectou: {ex.Message}");
                        }
                        finally
                        {
                            lock (SyncRoot)
                            {
                                if (ReferenceEquals(_activeFileConnection, fileSafeConn))
                                    _activeFileConnection = null;
                            }
                            await fileSafeConn.CloseQuietlyAsync().ConfigureAwait(false);
                        }

                        if (token.IsCancellationRequested || !safeConn.IsOpen)
                            break;

                        int retryDelayMs = wasRegistered ? 250 : 1500;
                        if (await DelayOrCancelAsync(retryDelayMs, token).ConfigureAwait(false))
                            break;
                    }
                }, token);
            }
        }

        void StopFileChannel()
        {
            CancellationTokenSource? toCancel;
            lock (fileChannelLock)
            {
                toCancel = fileChannelCts;
                fileChannelCts = null;
                fileChannelTask = null;
            }

            SafeWebSocketConnection? fileConn;
            lock (SyncRoot)
            {
                fileConn = _activeFileConnection;
                _activeFileConnection = null;
                _activeSessionToken = null;
            }

            if (fileConn is not null)
            {
                _ = fileConn.CloseQuietlyAsync();
            }

            if (toCancel is not null)
            {
                try { toCancel.Cancel(); } catch { }
                toCancel.Dispose();
            }
        }

        static async Task SendPongAsync(SafeWebSocketConnection conn, byte[] pongPacket, CancellationToken token)
        {
            try
            {
                await conn.WriteBinaryAsync(pongPacket, token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        static async Task SendJsonPongAsync(SafeWebSocketConnection conn, long? ts, CancellationToken token)
        {
            try
            {
                await conn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeLatencyPong,
                    Timestamp = ts,
                }, token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        async Task ActivateSessionAsync(string? techName, string? techAvatar, bool isUnattended)
        {
            var monitors = capturer.RefreshMonitors();
            capturer.SetSelectedMonitor(0);

            string resolvedName;
            lock (SyncRoot)
            {
                if (_isSessionActive)
                    return;

                resolvedName = !string.IsNullOrWhiteSpace(techName) && techName != "Técnico de Suporte"
                    ? techName
                    : (!string.IsNullOrWhiteSpace(_connectedTechnicianName) ? _connectedTechnicianName! : "Técnico de Suporte");
                _connectedTechnicianName = resolvedName;

                if (!string.IsNullOrWhiteSpace(techAvatar))
                    _connectedTechnicianAvatar = techAvatar;

                _sessionStartTime = DateTimeOffset.Now;
                _monitors = monitors;
                _selectedMonitorIndex = 0;
                _isSessionActive = true;
            }

            StartFileChannel();
            AcessoRemotoPromptForm.ApproveIfOpen();

            await safeConn.WriteJsonAsync(new AcessoRemotoMessage
            {
                Type = AcessoRemotoProtocol.TypeMonitorsList,
                Monitors = monitors,
                MonitorIndex = 0,
                AutoExtract = true,
                SupportsTiles = true,
                SupportsBinaryFiles = true,
                SupportsFileFlowControl = true,
                SupportsVideoSettings = true,
                SupportsAudio = true,
            }, ct).ConfigureAwait(false);

            UpdateState(
                AcessoRemotoConnectionPhase.SessionActive,
                isUnattended
                    ? "Técnico conectado via acesso não supervisionado! Compartilhando tela."
                    : "Técnico conectado! Compartilhando tela e controle ativo.",
                lastError: null,
                sessionActive: true,
                inputBlocked: false);

            AppendSystemChat(isUnattended
                ? "Técnico conectou via acesso não supervisionado."
                : "Técnico conectou à sessão de suporte.");
            StartStreaming();
            StartAudioStreaming();
            RaiseSessionStarted();
        }

        int failedPasswordAttempts = 0;
        long lastGlpiPasswordRefreshTick = 0;

        static bool FixedTimeSecretEquals(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;
            var aBytes = Encoding.UTF8.GetBytes(a);
            var bBytes = Encoding.UTF8.GetBytes(b);
            return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
        }

        async Task HandlePasswordAuthAsync(AcessoRemotoMessage authMsg)
        {
            bool alreadyActive;
            string expectedPwd;
            lock (SyncRoot)
            {
                alreadyActive = _isSessionActive;
                expectedPwd = !string.IsNullOrWhiteSpace(_unattendedPassword)
                    ? _unattendedPassword.Trim()
                    : (_password?.Trim() ?? "");
            }

            if (alreadyActive)
            {
                await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeAuthPasswordResult,
                    Success = true,
                    Unattended = true
                }, ct).ConfigureAwait(false);
                return;
            }

            if (failedPasswordAttempts >= 5)
            {
                AppDebugLog.Warn("AcessoRemoto", "Tentativa de autenticação manual bloqueada por excesso de falhas nesta sessão.");
                await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeAuthPasswordResult,
                    Success = false,
                    Message = "Muitas tentativas incorretas nesta sessão. Aguarde a aceitação do utilizador ou tente novamente mais tarde."
                }, ct).ConfigureAwait(false);
                return;
            }

            var attemptPwd = (authMsg.Password ?? "").Trim();

            if (string.IsNullOrWhiteSpace(expectedPwd) || !FixedTimeSecretEquals(attemptPwd, expectedPwd))
            {
                var loadedSettings = AppSettingsStore.Load();
                var loadedPwd = (loadedSettings.RemotoUnattendedPassword ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(loadedPwd))
                {
                    expectedPwd = loadedPwd;
                    lock (SyncRoot)
                    {
                        _unattendedPassword = loadedPwd;
                        _password = loadedPwd;
                    }
                }
            }

            if (!string.IsNullOrEmpty(attemptPwd) && !FixedTimeSecretEquals(attemptPwd, expectedPwd))
            {
                long nowTick = Environment.TickCount64;
                if (lastGlpiPasswordRefreshTick == 0 || (nowTick - lastGlpiPasswordRefreshTick) >= 10_000)
                {
                    lastGlpiPasswordRefreshTick = nowTick;
                    await TryRefreshPasswordFromGlpiWithoutReconnectAsync().ConfigureAwait(false);
                    lock (SyncRoot)
                    {
                        expectedPwd = !string.IsNullOrWhiteSpace(_unattendedPassword)
                            ? _unattendedPassword.Trim()
                            : (_password?.Trim() ?? "");
                    }
                }
            }

            if (string.IsNullOrEmpty(attemptPwd) || string.IsNullOrEmpty(expectedPwd))
            {
                await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeAuthPasswordResult,
                    Success = false,
                    Message = string.IsNullOrEmpty(expectedPwd)
                        ? "Este computador não possui senha de acesso configurada. Aguarde o cliente aceitar."
                        : "Informe a senha de acesso."
                }, ct).ConfigureAwait(false);
                return;
            }

            if (!FixedTimeSecretEquals(attemptPwd, expectedPwd))
            {
                failedPasswordAttempts++;
                AppDebugLog.Warn("AcessoRemoto", "Tentativa de autenticação manual por senha recusada (senha incorreta).");
                await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeAuthPasswordResult,
                    Success = false,
                    Message = "Senha incorreta. Verifique a senha e tente novamente."
                }, ct).ConfigureAwait(false);
                return;
            }

            failedPasswordAttempts = 0;
            AppDebugLog.Info("AcessoRemoto", "Sessão autorizada manualmente via senha durante espera de aceitação.");
            var tName = !string.IsNullOrWhiteSpace(authMsg.TechnicianName)
                ? authMsg.TechnicianName
                : (!string.IsNullOrWhiteSpace(authMsg.Sender) ? authMsg.Sender : "Técnico de Suporte");
            var tAvatar = authMsg.TechnicianAvatar;

            await safeConn.WriteJsonAsync(new AcessoRemotoMessage
            {
                Type = AcessoRemotoProtocol.TypeAuthPasswordResult,
                Success = true,
                Unattended = true
            }, ct).ConfigureAwait(false);

            await ActivateSessionAsync(tName, tAvatar, isUnattended: true).ConfigureAwait(false);
        }

        var inputChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        byte[]? latestHostMouseMove = null;
        using var inputWakeSignal = new SemaphoreSlim(0, 1);

        void SignalInputWake()
        {
            try
            {
                if (inputWakeSignal.CurrentCount == 0)
                    inputWakeSignal.Release();
            }
            catch { }
        }

        var inputWorkerTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await inputWakeSignal.WaitAsync(ct).ConfigureAwait(false);

                    while (inputChannel.Reader.TryRead(out var pkt))
                    {
                        if (AcessoRemotoClientPriorityMonitor.IsClientActive)
                            continue;

                        var (ax, ay, aw, ah) = capturer.GetActiveBounds();
                        AcessoRemotoInputHandler.HandleInputPacket(pkt, ax, ay, aw, ah);

                        if (pkt.Length >= 2 && pkt[0] == AcessoRemotoProtocol.OpInput
                            && pkt[1] is AcessoRemotoProtocol.InputMouseDown
                                or AcessoRemotoProtocol.InputMouseUp
                                or AcessoRemotoProtocol.InputMouseWheel
                                or AcessoRemotoProtocol.InputKeyDown
                                or AcessoRemotoProtocol.InputSpecialCad)
                        {
                            SignalCaptureWake();
                        }
                    }

                    var movePkt = Interlocked.Exchange(ref latestHostMouseMove, null);
                    if (movePkt is not null && !AcessoRemotoClientPriorityMonitor.IsClientActive)
                    {
                        var (ax, ay, aw, ah) = capturer.GetActiveBounds();
                        AcessoRemotoInputHandler.HandleInputPacket(movePkt, ax, ay, aw, ah);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }, ct);

        try
        {
            while (!ct.IsCancellationRequested && safeConn.IsOpen)
            {
                var (msgType, data) = await safeConn.ReadFullMessageMemoryAsync(ct).ConfigureAwait(false);
                if (msgType == WebSocketMessageType.Close)
                    break;

                if (msgType == WebSocketMessageType.Binary)
                {
                    if (data.Length >= 9 && data.Span[0] == AcessoRemotoProtocol.OpPing)
                    {
                        var pong = new byte[9];
                        pong[0] = AcessoRemotoProtocol.OpPong;
                        data.Span.Slice(1, 8).CopyTo(pong.AsSpan(1, 8));
                        _ = SendPongAsync(safeConn, pong, ct);
                        continue;
                    }

                    if (data.Length >= AcessoRemotoProtocol.BinaryFileAckHeaderSize && data.Span[0] == AcessoRemotoProtocol.OpFileAck)
                    {
                        HandleIncomingFileAck(data.Span);
                        continue;
                    }

                    bool active;
                    lock (SyncRoot)
                    {
                        active = _isSessionActive;
                    }
                    if (active)
                    {
                        var (pendingFileChunk, pendingLen) = ProcessBinaryPayloadSync(data);
                        if (pendingFileChunk != null)
                        {
                            // Nunca bloqueia o loop de leitura do canal principal e limita RAM de fallback (máx. 64 chunks).
                            if (Interlocked.Increment(ref mainFallbackQueuedBinaryChunks) <= MaxMainFallbackQueuedBinaryChunks &&
                                mainFallbackFileOpsChannel.Writer.TryWrite((null, pendingFileChunk, pendingLen)))
                            {
                                continue;
                            }

                            Interlocked.Decrement(ref mainFallbackQueuedBinaryChunks);
                            ArrayPool<byte>.Shared.Return(pendingFileChunk);
                            continue;
                        }
                    }

                    (byte[]? Rented, int Length) ProcessBinaryPayloadSync(ReadOnlyMemory<byte> payloadMemory)
                    {
                        var span = payloadMemory.Span;

                        if (span.Length > 0 && span[0] == AcessoRemotoProtocol.OpFileChunk)
                        {
                            if (AcessoRemotoProtocol.TryPeekBinaryFileChunkTransferId(span, out var peekTid) &&
                                IsTransferCancelled(peekTid))
                            {
                                return (null, 0);
                            }

                            byte[] rented = ArrayPool<byte>.Shared.Rent(span.Length);
                            span.CopyTo(rented);
                            return (rented, span.Length);
                        }

                        if (AcessoRemotoClientPriorityMonitor.IsClientActive)
                            return (null, 0);

                        if (span.Length >= 2 && span[0] == AcessoRemotoProtocol.OpInput)
                        {
                            TransferFlowController.NotifyUserInputActivity();
                            if (span[1] == AcessoRemotoProtocol.InputMouseMove)
                            {
                                Interlocked.Exchange(ref latestHostMouseMove, span.ToArray());
                            }
                            else
                            {
                                inputChannel.Writer.TryWrite(span.ToArray());
                            }
                            SignalInputWake();
                        }

                        return (null, 0);
                    }
                }
                else if (msgType == WebSocketMessageType.Text && data.Length > 0)
                {
                    AcessoRemotoMessage? msg;
                    try
                    {
                        msg = JsonSerializer.Deserialize<AcessoRemotoMessage>(data.Span);
                    }
                    catch
                    {
                        continue;
                    }

                    if (msg is null || string.IsNullOrEmpty(msg.Type))
                        continue;

                    // Proteção de autorização: bloqueia comandos de sessão/controle enquanto a sessão não estiver ativa (consentimento pendente)
                    if (msg.Type is not (
                        AcessoRemotoProtocol.TypeConfigUpdated or
                        AcessoRemotoProtocol.TypeTechnicianInfo or
                        AcessoRemotoProtocol.TypeAuthPassword or
                        AcessoRemotoProtocol.TypeSessionStarted or
                        AcessoRemotoProtocol.TypeSessionEnded or
                        AcessoRemotoProtocol.TypeLatencyPing))
                    {
                        bool isSessionActive;
                        lock (SyncRoot)
                        {
                            isSessionActive = _isSessionActive;
                        }

                        if (!isSessionActive)
                        {
                            AppDebugLog.Warn("AcessoRemoto", $"Comando '{msg.Type}' bloqueado porque a sessão ainda não foi autorizada.");
                            continue;
                        }
                    }

                    switch (msg.Type)
                    {
                        case AcessoRemotoProtocol.TypeLatencyPing:
                        {
                            _ = SendJsonPongAsync(safeConn, msg.Timestamp, ct);
                            break;
                        }
                        case AcessoRemotoProtocol.TypeConfigUpdated:
                        {
                            var isUnattended = msg.Unattended == true;
                            var pwd = msg.UnattendedPassword ?? "";
                            lock (SyncRoot)
                            {
                                _unattendedPassword = isUnattended ? pwd : "";
                                _password = _unattendedPassword;
                            }

                            var settings = AppSettingsStore.Load();
                            settings.RemotoUnattendedPassword = _unattendedPassword;
                            if (!string.IsNullOrWhiteSpace(msg.HostToken) && msg.HostToken != settings.RemotoHostToken)
                            {
                                settings.RemotoHostToken = msg.HostToken;
                            }
                            AppSettingsStore.Save(settings);

                            AppDebugLog.Info("AcessoRemoto", $"Configuração não supervisionada atualizada em tempo real via PUSH: Ativo = {isUnattended}");
                            RaiseStateChanged();
                            break;
                        }

                        case AcessoRemotoProtocol.TypeTechnicianInfo:
                        {
                            var tName = msg.TechnicianName ?? msg.Sender ?? "";
                            var tAvatar = msg.TechnicianAvatar;
                            if (msg.SupportsTiles.HasValue)
                                _viewerSupportsTiles = msg.SupportsTiles.Value;
                            if (msg.SupportsBinaryFiles.HasValue)
                                _viewerSupportsBinaryFiles = msg.SupportsBinaryFiles.Value;
                            if (msg.SupportsFileFlowControl.HasValue)
                                _viewerSupportsFileFlowControl = msg.SupportsFileFlowControl.Value;
                            if (msg.SupportsAudio.HasValue)
                                _viewerSupportsAudio = msg.SupportsAudio.Value;
                            if (msg.AudioEnabled.HasValue)
                                _audioEnabledByViewer = msg.AudioEnabled.Value;
                            bool activeAfterTechInfo;
                            lock (SyncRoot)
                            {
                                _connectedTechnicianName = !string.IsNullOrWhiteSpace(tName) ? tName : "Técnico de Suporte";
                                _connectedTechnicianAvatar = !string.IsNullOrWhiteSpace(tAvatar) ? tAvatar : null;
                                activeAfterTechInfo = _isSessionActive;
                            }
                            if (activeAfterTechInfo && _viewerSupportsAudio)
                            {
                                if (_audioEnabledByViewer)
                                    StartAudioStreaming();
                                else
                                    StopAudioStreaming();
                            }
                            AcessoRemotoPromptForm.UpdateTechnicianInfo(tName, tAvatar);
                            RaiseStateChanged();

                            if (!string.IsNullOrWhiteSpace(msg.Password))
                            {
                                await HandlePasswordAuthAsync(msg).ConfigureAwait(false);
                            }
                            break;
                        }

                        case AcessoRemotoProtocol.TypeAuthPassword:
                        {
                            await HandlePasswordAuthAsync(msg).ConfigureAwait(false);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeSessionStarted:
                        {
                            failedPasswordAttempts = 0;
                            lastGlpiPasswordRefreshTick = 0;
                            var techName = !string.IsNullOrWhiteSpace(msg.TechnicianName)
                                ? msg.TechnicianName
                                : (!string.IsNullOrWhiteSpace(msg.Sender) ? msg.Sender : "Técnico de Suporte");
                            var techAvatar = msg.TechnicianAvatar;

                            lock (SyncRoot)
                            {
                                if (!string.IsNullOrWhiteSpace(msg.SessionToken))
                                    _activeSessionToken = msg.SessionToken;

                                if (!string.IsNullOrWhiteSpace(_connectedTechnicianName))
                                    techName = _connectedTechnicianName!;
                                else
                                    _connectedTechnicianName = techName;

                                if (!string.IsNullOrWhiteSpace(_connectedTechnicianAvatar))
                                    techAvatar = _connectedTechnicianAvatar;
                                else if (!string.IsNullOrWhiteSpace(techAvatar))
                                    _connectedTechnicianAvatar = techAvatar;
                                else
                                    _connectedTechnicianAvatar = null;
                            }

                            // Pré-conecta o canal secundário de arquivos para estar pronto imediatamente
                            StartFileChannel();

                            if (msg.Unattended == true)
                            {
                                // Acesso não supervisionado autenticado via senha fixa:
                                // Não exibe prompt de consentimento, inicia imediatamente.
                                AppDebugLog.Info("AcessoRemoto", "Sessão não supervisionada autorizada por senha fixa.");
                                await ActivateSessionAsync(techName, techAvatar, isUnattended: true).ConfigureAwait(false);
                                break;
                            }

                            // Se estivermos no processo auxiliar LocalSystem (--remoto-system-helper) e o utilizador
                            // já estiver logado mas com o SistecHub fechado (sem interface para exibir o prompt de aceitação),
                            // não devemos deixar o técnico preso aguardando aceitação fantasma se não houver senha configurada.
                            if (AcessoRemotoSystemHelper.IsRunningAsSystemHelper
                                && !RemotoSasCoordinator.IsUserAgentActiveOnMachine()
                                && InteractiveUserAppLauncher.HasActiveInteractiveUserSessionWithShell())
                            {
                                string currentPwd;
                                lock (SyncRoot)
                                {
                                    currentPwd = !string.IsNullOrWhiteSpace(_unattendedPassword)
                                        ? _unattendedPassword.Trim()
                                        : (_password?.Trim() ?? "");
                                }

                                if (string.IsNullOrEmpty(currentPwd))
                                {
                                    StopFileChannel();
                                    AppDebugLog.Warn("AcessoRemoto", "Solicitação supervisionada recusada no SystemHelper porque o SistecHub do utilizador está fechado.");
                                    await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                                    {
                                        Type = AcessoRemotoProtocol.TypeError,
                                        Message = "O SistecHub está fechado no computador remoto."
                                    }, ct).ConfigureAwait(false);
                                    break;
                                }
                            }

                            UpdateState(
                                AcessoRemotoConnectionPhase.Connecting,
                                "Solicitação de acesso remoto recebida. Aguardando autorização...",
                                lastError: null,
                                sessionActive: false,
                                inputBlocked: false);

                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    bool accepted = await AcessoRemotoPromptForm.RequestConsentAsync(techName, techAvatar, timeoutSeconds: 45).ConfigureAwait(false);
                                    if (ct.IsCancellationRequested || !safeConn.IsOpen)
                                        return;

                                    lock (SyncRoot)
                                    {
                                        if (_isSessionActive)
                                            return;
                                    }

                                    if (!accepted)
                                    {
                                        StopFileChannel();
                                        AppDebugLog.Info("AcessoRemoto", "Sessão de acesso remoto recusada pelo utilizador local.");
                                        await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                                        {
                                            Type = AcessoRemotoProtocol.TypeSessionEnded,
                                            Message = "A solicitação de acesso remoto foi recusada pelo utilizador."
                                        }, ct).ConfigureAwait(false);

                                        UpdateState(
                                            AcessoRemotoConnectionPhase.ConnectedWaiting,
                                            "Acesso remoto recusado pelo utilizador.",
                                            lastError: null,
                                            sessionActive: false,
                                            inputBlocked: false);

                                        AppendSystemChat("A solicitação de acesso remoto foi recusada.");
                                        return;
                                    }

                                    await ActivateSessionAsync(techName, techAvatar, isUnattended: false).ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    AppDebugLog.Warn("AcessoRemoto", $"Erro ao processar consentimento: {ex.Message}");
                                }
                            }, ct);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeSessionEnded:
                        {
                            failedPasswordAttempts = 0;
                            lastGlpiPasswordRefreshTick = 0;
                            _viewerSupportsTiles = false;
                            _viewerSupportsBinaryFiles = false;
                            _viewerSupportsFileFlowControl = false;
                            _viewerSupportsAudio = false;
                            TransferFlowController.Reset();
                            lock (SyncRoot)
                            {
                                _connectedTechnicianName = null;
                                _connectedTechnicianAvatar = null;
                                _sessionStartTime = null;
                            }
                            AcessoRemotoPromptForm.CloseIfOpen();
                            AcessoRemotoInputHandler.BlockUserInput(false);
                            ResetSessionTransferAndVideoState();
                            StopFileChannel();
                            StopStreaming();

                            UpdateState(
                                AcessoRemotoConnectionPhase.ConnectedWaiting,
                                "Técnico desconectou. Aguardando próxima conexão...",
                                lastError: null,
                                sessionActive: false,
                                inputBlocked: false);

                            AppendSystemChat("Técnico desconectou da sessão.");
                            RaiseSessionEnded();
                            break;
                        }

                        case AcessoRemotoProtocol.TypeSelectMonitor:
                        {
                            int idx = msg.MonitorIndex ?? 0;
                            capturer.SetSelectedMonitor(idx);
                            lock (SyncRoot)
                            {
                                _selectedMonitorIndex = idx;
                            }
                            RaiseStateChanged();
                            break;
                        }

                        case AcessoRemotoProtocol.TypeVideoSettings:
                        {
                            bool isAuto = msg.QualityAuto ?? (!msg.Quality.HasValue || msg.Quality.Value <= 0);
                            int manualQuality = msg.Quality.HasValue
                                ? Math.Clamp(msg.Quality.Value, 10, 100)
                                : _quality;
                            int fpsOverride = msg.Fps.HasValue && msg.Fps.Value > 0
                                ? Math.Clamp(msg.Fps.Value, 10, 60)
                                : 0;
                            float manualScale = isAuto
                                ? 1.0f
                                : AcessoRemotoProtocol.ComputeManualVideoScaleFactor(manualQuality, msg.ScaleFactor);

                            _videoQualityAuto = isAuto;
                            _videoQualityManual = manualQuality;
                            _videoFpsOverride = fpsOverride;
                            _videoScaleFactorManual = manualScale;
                            Interlocked.Exchange(ref _forceNextKeyFrame, 1);
                            capturer.ResetFrameDiffCache();
                            SignalCaptureWake();
                            AppDebugLog.Info(
                                "AcessoRemoto",
                                $"Configuração de vídeo atualizada: Qualidade={(isAuto ? "Auto" : manualQuality + "%")}, Escala={(int)Math.Round(manualScale * 100)}%, FPS={(fpsOverride > 0 ? fpsOverride.ToString() : "Auto")}");

                            await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                            {
                                Type = AcessoRemotoProtocol.TypeVideoSettingsStatus,
                                QualityAuto = isAuto,
                                Quality = isAuto ? null : manualQuality,
                                Fps = fpsOverride > 0 ? fpsOverride : null,
                                ScaleFactor = isAuto ? null : manualScale,
                            }, ct).ConfigureAwait(false);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeAudioSettings:
                        {
                            bool enableAudio = msg.AudioEnabled ?? true;
                            _viewerSupportsAudio = true;
                            _audioEnabledByViewer = enableAudio;

                            if (enableAudio)
                            {
                                StartAudioStreaming();
                            }
                            else
                            {
                                StopAudioStreaming();
                            }

                            AppDebugLog.Info("AcessoRemoto", $"Configuração de áudio remoto atualizada: Ativo = {enableAudio}");
                            await SendAudioSettingsStatusAsync(enableAudio, _hostAudioAvailable, _hostAudioUnavailableReason).ConfigureAwait(false);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeFsTransferCancel:
                        {
                            HandleIncomingTransferCancel(msg.TransferId, msg.RemotePath ?? msg.Path);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeBlockInput:
                        {
                            bool block = msg.Blocked ?? false;
                            if (block)
                                AcessoRemotoClientPriorityMonitor.SetUserBlockedLocally(true);

                            var (success, errStr) = AcessoRemotoInputHandler.BlockUserInput(block);
                            bool effectiveBlocked;
                            lock (SyncRoot)
                            {
                                _isInputBlocked = block && success;
                                effectiveBlocked = _isInputBlocked;
                            }
                            AcessoRemotoClientPriorityMonitor.SetUserBlockedLocally(effectiveBlocked);
                            RaiseStateChanged();

                            await safeConn.WriteJsonAsync(new AcessoRemotoMessage
                            {
                                Type = AcessoRemotoProtocol.TypeBlockInputStatus,
                                Blocked = block,
                                Success = success,
                                Message = string.IsNullOrEmpty(errStr) ? null : errStr,
                            }, ct).ConfigureAwait(false);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeQuickAction:
                        {
                            AcessoRemotoInputHandler.ExecuteQuickAction(msg.Action);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeChatMessage:
                        {
                            var text = msg.Text ?? "";
                            if (AcessoRemotoClipboard.IsAutomatedFileTransferChatMessage(text))
                                break;

                            var sender = string.IsNullOrWhiteSpace(msg.Sender) ? "Técnico" : msg.Sender;
                            var time = string.IsNullOrWhiteSpace(msg.Time) ? DateTime.Now.ToString("HH:mm") : msg.Time;
                            AddChatEntry(new AcessoRemotoChatEntry(
                                Sender: sender,
                                Text: text,
                                Time: time,
                                IsFromTechnician: true,
                                IsSystemEvent: false));

                            AcessoRemotoChatForm.ShowOrActivateChat();
                            break;
                        }

                        case AcessoRemotoProtocol.TypeClipboardText:
                        {
                            if (!string.IsNullOrEmpty(msg.Text))
                            {
                                AcessoRemotoClipboard.ApplyRemoteTextToLocalClipboard(msg.Text);
                            }
                            break;
                        }

                        case AcessoRemotoProtocol.TypeFsList:
                        {
                            DispatchDirectoryListing(msg.Path, ct);
                            break;
                        }

                        case AcessoRemotoProtocol.TypeClipboardFileChunk:
                        case AcessoRemotoProtocol.TypeFsUploadChunk:
                        {
                            if (IsTransferCancelled(msg.TransferId))
                                break;

                            // Limita fila de fallback JSON no canal principal para evitar acúmulo ilimitado de RAM.
                            if (Interlocked.Increment(ref mainFallbackQueuedBulkJsonChunks) <= MaxMainFallbackQueuedBinaryChunks)
                            {
                                if (!mainFallbackFileOpsChannel.Writer.TryWrite((msg, null, 0)))
                                {
                                    Interlocked.Decrement(ref mainFallbackQueuedBulkJsonChunks);
                                }
                            }
                            else
                            {
                                Interlocked.Decrement(ref mainFallbackQueuedBulkJsonChunks);
                            }
                            break;
                        }

                        case AcessoRemotoProtocol.TypeClipboardFilesAdvertisement:
                        case AcessoRemotoProtocol.TypeClipboardFileRequest:
                        case AcessoRemotoProtocol.TypeFsDownloadStart:
                        case AcessoRemotoProtocol.TypeFsDelete:
                        case AcessoRemotoProtocol.TypeFsMkdir:
                        {
                            // Nunca bloqueia o loop principal do WebSocket em operações de arquivo.
                            mainFallbackFileOpsChannel.Writer.TryWrite((msg, null, 0));
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            inputChannel.Writer.TryComplete();
            mainFallbackFileOpsChannel.Writer.TryComplete();
            fileOpsChannel.Writer.TryComplete();
            StopFileChannel();
            try { await Task.WhenAny(fileOpsConsumerTask, Task.Delay(500)).ConfigureAwait(false); } catch { }
            _viewerSupportsTiles = false;
            _viewerSupportsBinaryFiles = false;
            _viewerSupportsFileFlowControl = false;
            _viewerSupportsAudio = false;
            TransferFlowController.Reset();
            _currentCapturer = null;
            _lastSentCursorState = null;
            ResetSessionTransferAndVideoState();
            StopStreaming();
            AcessoRemotoInputHandler.BlockUserInput(false);
            AcessoRemotoClientPriorityMonitor.SetUserBlockedLocally(false);
            RaiseSessionEnded();
        }
    }

    static Stream? OpenPullStreamFromViewer(
        SafeWebSocketConnection safeConn,
        IReadOnlyList<AcessoRemotoClipboardFileItem> filesAd,
        int fileIndex,
        CancellationToken ct)
    {
        if (fileIndex < 0 || fileIndex >= filesAd.Count)
            return null;

        var item = filesAd[fileIndex];
        if (item.IsDir)
            return null;

        string transferId = Guid.NewGuid().ToString("N");
        var pullStream = new RemoteClipboardPullStream(
            item.Size,
            onChunkConsumed: ackedOffset => SendFileAckIfSupported(
                safeConn,
                AcessoRemotoProtocol.FileSubTypeClipboard,
                ackedOffset,
                transferId,
                ct),
            onCancelled: () =>
            {
                MarkTransferCancelled(transferId);
                ActiveClipboardPullStreams.TryRemove(transferId, out _);
                _ = SendTransferCancelToViewerAsync(safeConn, transferId);
            });
        ActiveClipboardPullStreams[transferId] = pullStream;

        _ = Task.Run(async () =>
        {
            try
            {
                await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeClipboardFileRequest,
                    FileIndex = fileIndex,
                    TransferId = transferId
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ActiveClipboardPullStreams.TryRemove(transferId, out _);
                pullStream.PushChunk(Array.Empty<byte>(), true, ex.Message);
            }
        }, ct);

        return pullStream;
    }

    static async Task<ClientWebSocket> ConnectDedicatedFileSocketAsync(Uri fileUri, Uri fallbackUri, CancellationToken ct)
    {
        static ClientWebSocket CreateConfiguredSocket()
        {
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws.Options.SetBuffer(
                AcessoRemotoProtocol.DedicatedWebSocketBufferSize,
                AcessoRemotoProtocol.DedicatedWebSocketBufferSize);
            return ws;
        }

        if (!fileUri.Equals(fallbackUri))
        {
            var primaryWs = CreateConfiguredSocket();
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(6));
                await primaryWs.ConnectAsync(fileUri, connectCts.Token).ConfigureAwait(false);
                return primaryWs;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                primaryWs.Dispose();
                throw;
            }
            catch
            {
                primaryWs.Dispose();
            }
        }

        var fallbackWs = CreateConfiguredSocket();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await fallbackWs.ConnectAsync(fallbackUri, connectCts.Token).ConfigureAwait(false);
            return fallbackWs;
        }
        catch
        {
            fallbackWs.Dispose();
            throw;
        }
    }

    static async Task<int> ReadChunkFullAsync(FileStream fs, byte[] buffer, int maxBytes, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < maxBytes)
        {
            int n = await fs.ReadAsync(buffer.AsMemory(totalRead, maxBytes - totalRead), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            totalRead += n;
        }
        return totalRead;
    }

    static async Task HandleClipboardFileRequestAsync(
        SafeWebSocketConnection safeConn,
        int fileIndex,
        string transferId,
        CancellationToken ct)
    {
        AcessoRemotoClipboardFileItem? item;
        lock (SyncRoot)
        {
            item = _hostAdvertisedFiles.FirstOrDefault(f => f.Index == fileIndex);
        }

        if (item is null || string.IsNullOrEmpty(item.FullPath) || !File.Exists(item.FullPath))
        {
            try
            {
                await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeClipboardFileChunk,
                    TransferId = transferId,
                    FileIndex = fileIndex,
                    Message = "Arquivo não encontrado na área de transferência remota.",
                    IsLast = true
                }, ct).ConfigureAwait(false);
            }
            catch { }
            return;
        }

        long offset = 0;
        string effectiveTransferId = string.IsNullOrWhiteSpace(transferId) ? Guid.NewGuid().ToString("N") : transferId;
        if (IsTransferCancelled(effectiveTransferId))
            return;

        using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ActiveOutgoingTransferCts[effectiveTransferId] = transferCts;
        var transferToken = transferCts.Token;
        if (IsTransferCancelled(effectiveTransferId))
        {
            ActiveOutgoingTransferCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(effectiveTransferId, transferCts));
            return;
        }

        using var transferScope = TransferFlowController.BeginTransfer(effectiveTransferId, flowControlEnabled: _viewerSupportsFileFlowControl);

        try
        {
            using var fs = new FileStream(
                item.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: AcessoRemotoProtocol.DedicatedFileChunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long totalSize = fs.Length;

            if (totalSize == 0)
            {
                if (transferToken.IsCancellationRequested || IsTransferCancelled(effectiveTransferId))
                    return;
                Volatile.Write(ref _lastFileActivityTick, Environment.TickCount64);
                await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeClipboardFileChunk,
                    TransferId = effectiveTransferId,
                    FileIndex = fileIndex,
                    Offset = 0,
                    TotalSize = 0,
                    ChunkB64 = "",
                    IsLast = true
                }, ct).ConfigureAwait(false);
                return;
            }

            byte[] currentBuf = ArrayPool<byte>.Shared.Rent(AcessoRemotoProtocol.DedicatedFileChunkSize);
            byte[] nextBuf = ArrayPool<byte>.Shared.Rent(AcessoRemotoProtocol.DedicatedFileChunkSize);
            Task<int>? pendingReadTask = null;

            try
            {
                int firstChunkSize = IsFileChannelOpen()
                    ? AcessoRemotoProtocol.DedicatedFileChunkSize
                    : AcessoRemotoProtocol.DefaultFileChunkSize;
                int currentRead = await ReadChunkFullAsync(fs, currentBuf, firstChunkSize, transferToken).ConfigureAwait(false);

                while (!transferToken.IsCancellationRequested && !IsTransferCancelled(effectiveTransferId) && safeConn.IsOpen)
                {
                    bool isLast = currentRead <= 0 || (offset + currentRead) >= totalSize;
                    long effectiveTotalSize = currentRead <= 0 ? offset : totalSize;

                    if (offset > 0 && currentRead > 0)
                    {
                        bool hasFileChannel = IsFileChannelOpen();
                        int windowChunkSize = hasFileChannel
                            ? AcessoRemotoProtocol.DedicatedFileChunkSize
                            : AcessoRemotoProtocol.DefaultFileChunkSize;
                        _ = await TransferFlowController.WaitForWindowSlotAsync(
                            effectiveTransferId,
                            offset,
                            hasFileChannel,
                            transferToken,
                            windowChunkSize).ConfigureAwait(false);

                        if (TransferFlowController.IsTransferClosedOrTimedOut(effectiveTransferId) ||
                            transferToken.IsCancellationRequested ||
                            IsTransferCancelled(effectiveTransferId))
                            break;
                    }

                    // Double-buffering: pré-lê o próximo pedaço enquanto o atual viaja na rede.
                    if (!isLast)
                    {
                        int nextChunkSize = IsFileChannelOpen()
                            ? AcessoRemotoProtocol.DedicatedFileChunkSize
                            : AcessoRemotoProtocol.DefaultFileChunkSize;
                        pendingReadTask = ReadChunkFullAsync(fs, nextBuf, nextChunkSize, transferToken);
                    }

                    if (transferToken.IsCancellationRequested || IsTransferCancelled(effectiveTransferId))
                        break;

                    Volatile.Write(ref _lastFileActivityTick, Environment.TickCount64);
                    long sendStart = Stopwatch.GetTimestamp();
                    bool usedFileChannel;
                    if (_viewerSupportsBinaryFiles)
                    {
                        var (pktBuf, pktLen) = AcessoRemotoProtocol.RentAndBuildBinaryFileChunkPacket(
                            AcessoRemotoProtocol.FileSubTypeClipboard,
                            isLast,
                            suppressList: false,
                            autoExtract: false,
                            offset,
                            effectiveTotalSize,
                            fileIndex,
                            effectiveTransferId,
                            null,
                            currentRead > 0 ? currentBuf.AsSpan(0, currentRead) : ReadOnlySpan<byte>.Empty);
                        try
                        {
                            // Usa o token de sessão (ct) no SendAsync para cancelar a transferência sem abortar o WebSocket
                            usedFileChannel = await WriteFileOrFallbackBinaryAsync(safeConn, new ReadOnlyMemory<byte>(pktBuf, 0, pktLen), ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(pktBuf);
                        }
                    }
                    else
                    {
                        string b64 = currentRead > 0 ? Convert.ToBase64String(currentBuf, 0, currentRead) : "";
                        usedFileChannel = await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                        {
                            Type = AcessoRemotoProtocol.TypeClipboardFileChunk,
                            TransferId = effectiveTransferId,
                            FileIndex = fileIndex,
                            Offset = offset,
                            TotalSize = effectiveTotalSize,
                            ChunkB64 = b64,
                            IsLast = isLast
                        }, ct).ConfigureAwait(false);
                    }
                    double sendMs = Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds;

                    offset += Math.Max(0, currentRead);
                    TransferFlowController.OnChunkSent(effectiveTransferId, offset);
                    if (isLast)
                        break;

                    int paceMs = TransferFlowController.ComputeNextChunkDelayMs(usedFileChannel, sendMs);
                    if (paceMs > 0)
                        await Task.Delay(paceMs, transferToken).ConfigureAwait(false);

                    currentRead = await pendingReadTask!.ConfigureAwait(false);
                    pendingReadTask = null;
                    (currentBuf, nextBuf) = (nextBuf, currentBuf);
                }
            }
            finally
            {
                if (pendingReadTask is not null)
                {
                    try { await pendingReadTask.ConfigureAwait(false); } catch { }
                }
                ArrayPool<byte>.Shared.Return(currentBuf);
                ArrayPool<byte>.Shared.Return(nextBuf);
            }
        }
        catch (OperationCanceledException)
        {
            // Transferência cancelada pelo técnico ou sessão encerrada
        }
        catch (Exception ex)
        {
            if (!transferToken.IsCancellationRequested && !IsTransferCancelled(effectiveTransferId))
            {
                try
                {
                    await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                    {
                        Type = AcessoRemotoProtocol.TypeClipboardFileChunk,
                        TransferId = effectiveTransferId,
                        FileIndex = fileIndex,
                        Message = ex.Message,
                        IsLast = true
                    }, ct).ConfigureAwait(false);
                }
                catch { }
            }
        }
        finally
        {
            ActiveOutgoingTransferCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(effectiveTransferId, transferCts));
        }
    }

    static async Task HandleFileDownloadAsync(
        SafeWebSocketConnection safeConn,
        string remotePath,
        string transferId,
        CancellationToken ct)
    {
        string? tempZipToCleanup = null;
        string resolvedRemotePath = AcessoRemotoFileSystem.ResolvePath(remotePath);
        string actualFilePath = resolvedRemotePath;
        string fileName = Path.GetFileName(resolvedRemotePath.TrimEnd('\\', '/'));
        long offset = 0;
        string effectiveTransferId = string.IsNullOrWhiteSpace(transferId) ? Guid.NewGuid().ToString("N") : transferId;
        if (IsTransferCancelled(effectiveTransferId))
            return;

        using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ActiveOutgoingTransferCts[effectiveTransferId] = transferCts;
        var transferToken = transferCts.Token;
        if (IsTransferCancelled(effectiveTransferId))
        {
            ActiveOutgoingTransferCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(effectiveTransferId, transferCts));
            return;
        }

        using var transferScope = TransferFlowController.BeginTransfer(effectiveTransferId, flowControlEnabled: _viewerSupportsFileFlowControl);

        try
        {
            if (Directory.Exists(resolvedRemotePath))
            {
                // Compacta a pasta remotamente para transferi-la completa em formato .zip
                string zipName = $"{fileName}.zip";
                tempZipToCleanup = Path.Combine(Path.GetTempPath(), $"sistec_dir_{Guid.NewGuid():N}_{zipName}");
                System.IO.Compression.ZipFile.CreateFromDirectory(resolvedRemotePath, tempZipToCleanup, System.IO.Compression.CompressionLevel.Fastest, includeBaseDirectory: true);
                actualFilePath = tempZipToCleanup;
                fileName = zipName;
                if (transferToken.IsCancellationRequested || IsTransferCancelled(effectiveTransferId))
                    return;
            }
            else if (!File.Exists(resolvedRemotePath))
            {
                throw new FileNotFoundException($"Arquivo ou pasta não encontrada: {resolvedRemotePath}");
            }

            using var fs = new FileStream(
                actualFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: AcessoRemotoProtocol.DedicatedFileChunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long totalSize = fs.Length;

            if (totalSize == 0)
            {
                if (transferToken.IsCancellationRequested || IsTransferCancelled(effectiveTransferId))
                    return;
                Volatile.Write(ref _lastFileActivityTick, Environment.TickCount64);
                await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                {
                    Type = AcessoRemotoProtocol.TypeFsDownloadChunk,
                    TransferId = effectiveTransferId,
                    FileName = fileName,
                    Offset = 0,
                    TotalSize = 0,
                    ChunkB64 = "",
                    IsLast = true,
                }, ct).ConfigureAwait(false);
                return;
            }

            byte[] currentBuf = ArrayPool<byte>.Shared.Rent(AcessoRemotoProtocol.DedicatedFileChunkSize);
            byte[] nextBuf = ArrayPool<byte>.Shared.Rent(AcessoRemotoProtocol.DedicatedFileChunkSize);
            Task<int>? pendingReadTask = null;

            try
            {
                int firstChunkSize = IsFileChannelOpen()
                    ? AcessoRemotoProtocol.DedicatedFileChunkSize
                    : AcessoRemotoProtocol.DefaultFileChunkSize;
                int currentRead;
                try
                {
                    currentRead = await ReadChunkFullAsync(fs, currentBuf, firstChunkSize, transferToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!transferToken.IsCancellationRequested && !IsTransferCancelled(effectiveTransferId))
                    {
                        try
                        {
                            await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                            {
                                Type = AcessoRemotoProtocol.TypeFsDownloadChunk,
                                TransferId = effectiveTransferId,
                                Message = ex.Message,
                                IsLast = true,
                            }, ct).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    return;
                }

                while (!transferToken.IsCancellationRequested && !IsTransferCancelled(effectiveTransferId) && safeConn.IsOpen)
                {
                    bool isLast = currentRead <= 0 || (offset + currentRead) >= totalSize;
                    long effectiveTotalSize = currentRead <= 0 ? offset : totalSize;

                    if (offset > 0 && currentRead > 0)
                    {
                        bool hasFileChannel = IsFileChannelOpen();
                        int windowChunkSize = hasFileChannel
                            ? AcessoRemotoProtocol.DedicatedFileChunkSize
                            : AcessoRemotoProtocol.DefaultFileChunkSize;
                        _ = await TransferFlowController.WaitForWindowSlotAsync(
                            effectiveTransferId,
                            offset,
                            hasFileChannel,
                            transferToken,
                            windowChunkSize).ConfigureAwait(false);

                        if (TransferFlowController.IsTransferClosedOrTimedOut(effectiveTransferId) ||
                            transferToken.IsCancellationRequested ||
                            IsTransferCancelled(effectiveTransferId))
                            return;
                    }

                    // Double-buffering: inicia leitura do próximo bloco em paralelo com o envio na rede.
                    if (!isLast)
                    {
                        int nextChunkSize = IsFileChannelOpen()
                            ? AcessoRemotoProtocol.DedicatedFileChunkSize
                            : AcessoRemotoProtocol.DefaultFileChunkSize;
                        pendingReadTask = ReadChunkFullAsync(fs, nextBuf, nextChunkSize, transferToken);
                    }

                    if (transferToken.IsCancellationRequested || IsTransferCancelled(effectiveTransferId))
                        return;

                    bool usedFileChannel;
                    double sendMs;
                    try
                    {
                        Volatile.Write(ref _lastFileActivityTick, Environment.TickCount64);
                        long sendStart = Stopwatch.GetTimestamp();
                        if (_viewerSupportsBinaryFiles)
                        {
                            var (pktBuf, pktLen) = AcessoRemotoProtocol.RentAndBuildBinaryFileChunkPacket(
                                AcessoRemotoProtocol.FileSubTypeDownload,
                                isLast,
                                suppressList: false,
                                autoExtract: false,
                                offset,
                                effectiveTotalSize,
                                -1,
                                effectiveTransferId,
                                fileName,
                                currentRead > 0 ? currentBuf.AsSpan(0, currentRead) : ReadOnlySpan<byte>.Empty);
                            try
                            {
                                // Usa o token de sessão (ct) no SendAsync para cancelar a transferência sem abortar o WebSocket
                                usedFileChannel = await WriteFileOrFallbackBinaryAsync(safeConn, new ReadOnlyMemory<byte>(pktBuf, 0, pktLen), ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(pktBuf);
                            }
                        }
                        else
                        {
                            string b64 = currentRead > 0 ? Convert.ToBase64String(currentBuf, 0, currentRead) : "";
                            usedFileChannel = await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                            {
                                Type = AcessoRemotoProtocol.TypeFsDownloadChunk,
                                TransferId = effectiveTransferId,
                                FileName = fileName,
                                Offset = offset,
                                TotalSize = effectiveTotalSize,
                                ChunkB64 = b64,
                                IsLast = isLast,
                            }, ct).ConfigureAwait(false);
                        }
                        sendMs = Stopwatch.GetElapsedTime(sendStart).TotalMilliseconds;
                    }
                    catch
                    {
                        return;
                    }

                    offset += Math.Max(0, currentRead);
                    TransferFlowController.OnChunkSent(effectiveTransferId, offset);
                    if (isLast)
                        return;

                    int paceMs = TransferFlowController.ComputeNextChunkDelayMs(usedFileChannel, sendMs);
                    if (paceMs > 0)
                        await Task.Delay(paceMs, transferToken).ConfigureAwait(false);

                    try
                    {
                        currentRead = await pendingReadTask!.ConfigureAwait(false);
                        pendingReadTask = null;
                    }
                    catch (OperationCanceledException)
                    {
                        pendingReadTask = null;
                        return;
                    }
                    catch (Exception ex)
                    {
                        pendingReadTask = null;
                        if (!transferToken.IsCancellationRequested && !IsTransferCancelled(effectiveTransferId))
                        {
                            try
                            {
                                await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                                {
                                    Type = AcessoRemotoProtocol.TypeFsDownloadChunk,
                                    TransferId = effectiveTransferId,
                                    Message = ex.Message,
                                    IsLast = true,
                                }, ct).ConfigureAwait(false);
                            }
                            catch { }
                        }
                        return;
                    }

                    (currentBuf, nextBuf) = (nextBuf, currentBuf);
                }
            }
            finally
            {
                if (pendingReadTask is not null)
                {
                    try { await pendingReadTask.ConfigureAwait(false); } catch { }
                }
                ArrayPool<byte>.Shared.Return(currentBuf);
                ArrayPool<byte>.Shared.Return(nextBuf);
            }
        }
        catch (OperationCanceledException)
        {
            // Transferência cancelada pelo técnico ou sessão encerrada
        }
        catch (Exception ex)
        {
            if (!transferToken.IsCancellationRequested && !IsTransferCancelled(effectiveTransferId))
            {
                try
                {
                    await WriteFileOrFallbackJsonAsync(safeConn, new AcessoRemotoMessage
                    {
                        Type = AcessoRemotoProtocol.TypeFsDownloadChunk,
                        TransferId = effectiveTransferId,
                        Message = ex.Message,
                        IsLast = true,
                    }, ct).ConfigureAwait(false);
                }
                catch { }
            }
        }
        finally
        {
            ActiveOutgoingTransferCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(effectiveTransferId, transferCts));
            if (tempZipToCleanup != null)
            {
                try { if (File.Exists(tempZipToCleanup)) File.Delete(tempZipToCleanup); } catch { }
            }
        }
    }

    internal static async Task RunAgentSessionForTestAsync(
        ClientWebSocket hostWs,
        string assignedId,
        string unattendedPassword,
        CancellationToken ct)
    {
        using var safeConn = new SafeWebSocketConnection(hostWs);
        using var capturer = new AcessoRemotoScreenCapturer(0, _quality);
        _currentCapturer = capturer;

        lock (SyncRoot)
        {
            _serverUrl = "";
            _assignedId = assignedId;
            _requestedId = assignedId;
            _unattendedPassword = unattendedPassword;
            _password = unattendedPassword;
            _isSessionActive = false;
            _isInputBlocked = false;
            _activeConnection = safeConn;
            _monitors = capturer.RefreshMonitors();
        }

        try
        {
            await HandleActiveAgentAsync(safeConn, capturer, 15, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (SyncRoot)
            {
                if (ReferenceEquals(_activeConnection, safeConn))
                    _activeConnection = null;
                _isSessionActive = false;
                _isInputBlocked = false;
                _connectedTechnicianName = null;
                _connectedTechnicianAvatar = null;
                _sessionStartTime = null;
            }
            _currentCapturer = null;
            AcessoRemotoInputHandler.BlockUserInput(false);
            await safeConn.CloseQuietlyAsync().ConfigureAwait(false);
        }
    }

    static async Task<bool> DelayOrCancelAsync(int milliseconds, CancellationToken ct)
    {
        try
        {
            await Task.Delay(milliseconds, ct).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    sealed class SafeWebSocketConnection : IDisposable
    {
        readonly ClientWebSocket _ws;
        readonly SemaphoreSlim _writeLock = new(1, 1);
        readonly byte[] _readBuffer;
        readonly MemoryStream _readStream;
        int _pendingHighPriorityWrites;
        byte[]? _latestCursorPacket;

        public SafeWebSocketConnection(ClientWebSocket ws, int readBufferSize = 68 * 1024)
        {
            _ws = ws;
            int safeSize = Math.Max(16 * 1024, readBufferSize);
            _readBuffer = new byte[safeSize];
            _readStream = new MemoryStream(safeSize);
        }

        public bool IsOpen => _ws.State == WebSocketState.Open;

        public void EnqueueLatestCursorPacket(byte[] packet)
        {
            Interlocked.Exchange(ref _latestCursorPacket, packet);
            if (_writeLock.CurrentCount > 0)
            {
                _ = FlushPendingCursorAsync();
            }
        }

        async Task FlushPendingCursorAsync()
        {
            if (!await _writeLock.WaitAsync(0).ConfigureAwait(false))
                return;

            try
            {
                while (true)
                {
                    var cursor = Interlocked.Exchange(ref _latestCursorPacket, null);
                    if (cursor is null || _ws.State != WebSocketState.Open)
                        break;

                    await _ws.SendAsync(
                        new ArraySegment<byte>(cursor),
                        WebSocketMessageType.Binary,
                        endOfMessage: true,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                _writeLock.Release();
            }
        }

        async Task FlushPendingCursorUnderLockAsync(CancellationToken ct)
        {
            var cursor = Interlocked.Exchange(ref _latestCursorPacket, null);
            if (cursor is not null && _ws.State == WebSocketState.Open)
            {
                await _ws.SendAsync(
                    new ArraySegment<byte>(cursor),
                    WebSocketMessageType.Binary,
                    endOfMessage: true,
                    ct).ConfigureAwait(false);
            }
        }

        public async Task WriteBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Interlocked.Increment(ref _pendingHighPriorityWrites);
            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
                    if (_ws.State == WebSocketState.Open)
                    {
                        await _ws.SendAsync(
                            data,
                            WebSocketMessageType.Binary,
                            endOfMessage: true,
                            ct).ConfigureAwait(false);
                    }
                    await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _pendingHighPriorityWrites);
            }
        }

        public async Task WriteLowPriorityBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            int yields = 0;
            while (Volatile.Read(ref _pendingHighPriorityWrites) > 0 && yields < 12 && !ct.IsCancellationRequested)
            {
                await Task.Delay(4, ct).ConfigureAwait(false);
                yields++;
            }

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
                if (_ws.State == WebSocketState.Open)
                {
                    await _ws.SendAsync(
                        data,
                        WebSocketMessageType.Binary,
                        endOfMessage: true,
                        ct).ConfigureAwait(false);
                }
                await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task WriteJsonAsync(AcessoRemotoMessage message, CancellationToken ct)
        {
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(message);
            Interlocked.Increment(ref _pendingHighPriorityWrites);
            try
            {
                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
                    if (_ws.State == WebSocketState.Open)
                    {
                        await _ws.SendAsync(
                            new ArraySegment<byte>(jsonBytes),
                            WebSocketMessageType.Text,
                            endOfMessage: true,
                            ct).ConfigureAwait(false);
                    }
                    await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _pendingHighPriorityWrites);
            }
        }

        public async Task WriteLowPriorityJsonAsync(AcessoRemotoMessage message, CancellationToken ct)
        {
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(message);
            int yields = 0;
            while (Volatile.Read(ref _pendingHighPriorityWrites) > 0 && yields < 12 && !ct.IsCancellationRequested)
            {
                await Task.Delay(4, ct).ConfigureAwait(false);
                yields++;
            }

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
                if (_ws.State == WebSocketState.Open)
                {
                    await _ws.SendAsync(
                        new ArraySegment<byte>(jsonBytes),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        ct).ConfigureAwait(false);
                }
                await FlushPendingCursorUnderLockAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<(WebSocketMessageType MessageType, ReadOnlyMemory<byte> Data)> ReadFullMessageMemoryAsync(CancellationToken ct)
        {
            var firstResult = await _ws.ReceiveAsync(new ArraySegment<byte>(_readBuffer), ct).ConfigureAwait(false);
            if (firstResult.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty);

            if (firstResult.EndOfMessage)
            {
                if (firstResult.Count <= 0)
                    return (firstResult.MessageType, ReadOnlyMemory<byte>.Empty);

                return (firstResult.MessageType, new ReadOnlyMemory<byte>(_readBuffer, 0, firstResult.Count));
            }

            _readStream.Position = 0;
            _readStream.SetLength(0);
            if (firstResult.Count > 0)
                _readStream.Write(_readBuffer, 0, firstResult.Count);

            while (true)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(_readBuffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return (WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty);

                if (result.Count > 0)
                    _readStream.Write(_readBuffer, 0, result.Count);

                if (result.EndOfMessage)
                {
                    if (_readStream.TryGetBuffer(out var seg))
                        return (result.MessageType, seg.AsMemory());
                    return (result.MessageType, _readStream.ToArray());
                }
            }
        }

        public async Task<(WebSocketMessageType MessageType, byte[] Data)> ReadFullMessageAsync(CancellationToken ct)
        {
            var firstResult = await _ws.ReceiveAsync(new ArraySegment<byte>(_readBuffer), ct).ConfigureAwait(false);
            if (firstResult.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, Array.Empty<byte>());

            if (firstResult.EndOfMessage)
            {
                if (firstResult.Count <= 0)
                    return (firstResult.MessageType, Array.Empty<byte>());

                var singleData = new byte[firstResult.Count];
                Buffer.BlockCopy(_readBuffer, 0, singleData, 0, firstResult.Count);
                return (firstResult.MessageType, singleData);
            }

            _readStream.Position = 0;
            _readStream.SetLength(0);
            if (firstResult.Count > 0)
                _readStream.Write(_readBuffer, 0, firstResult.Count);

            while (true)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(_readBuffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return (WebSocketMessageType.Close, Array.Empty<byte>());

                if (result.Count > 0)
                    _readStream.Write(_readBuffer, 0, result.Count);

                if (result.EndOfMessage)
                    return (result.MessageType, _readStream.ToArray());
            }
        }

        public async Task CloseQuietlyAsync()
        {
            try
            {
                if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignorado
            }
        }

        public void Dispose()
        {
            _readStream.Dispose();
            _writeLock.Dispose();
            _ws.Dispose();
        }
    }
}

