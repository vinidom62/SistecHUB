using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SistecHub.Modulos.AcessoRemoto;

/// <summary>
/// Bloqueia apenas a entrada física local (mouse e teclado) por meio de hooks de baixo nível
/// (WH_MOUSE_LL / WH_KEYBOARD_LL), permitindo que entradas injetadas pelo técnico remoto
/// (SendInput com RemoteInputMarker / LLMHF_INJECTED / LLKHF_INJECTED) continuem funcionando normalmente.
/// </summary>
internal static class AcessoRemotoPhysicalInputBlocker
{
    const int WH_KEYBOARD_LL = 13;
    const int WH_MOUSE_LL = 14;

    const int WM_LBUTTONUP = 0x0202;
    const int WM_RBUTTONUP = 0x0205;
    const int WM_MBUTTONUP = 0x0208;
    const int WM_XBUTTONUP = 0x020C;
    const int WM_LBUTTONDOWN = 0x0201;
    const int WM_RBUTTONDOWN = 0x0204;
    const int WM_MBUTTONDOWN = 0x0207;
    const int WM_XBUTTONDOWN = 0x020B;

    const int WM_KEYDOWN = 0x0100;
    const int WM_KEYUP = 0x0101;
    const int WM_SYSKEYDOWN = 0x0104;
    const int WM_SYSKEYUP = 0x0105;

    const uint WM_TIMER = 0x0113;
    const uint WM_QUIT = 0x0012;
    const uint PM_NOREMOVE = 0x0000;

    const uint LLMHF_INJECTED = 0x00000001;
    const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
    const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;
    const uint LLKHF_INJECTED = 0x00000010;

    sealed class HookWorkerSession
    {
        public volatile bool StopRequested;
        public uint ThreadId;
    }

    static readonly object SyncRoot = new();
    static Thread? _hookThread;
    static HookWorkerSession? _workerSession;

    static nint _mouseHook;
    static nint _keyboardHook;
    static HookProc? _mouseProcDelegate;
    static HookProc? _keyboardProcDelegate;
    static string? _hookedDesktopName;

    // Acessados exclusivamente na thread do hook
    static readonly HashSet<uint> BlockedPhysicalKeys = new();
    static int _blockedMouseButtonsMask;

    internal static bool IsBlockingActive
    {
        get
        {
            lock (SyncRoot)
            {
                return _hookThread is { IsAlive: true } && _workerSession is { StopRequested: false };
            }
        }
    }

    public static (bool Success, string ErrorMessage) SetBlocked(bool block)
    {
        lock (SyncRoot)
        {
            if (!block)
            {
                StopLocked();
                return (true, "");
            }

            if (_hookThread is { IsAlive: true } && _workerSession is { StopRequested: false })
                return (true, "");

            StopLocked();

            return StartHookThreadLocked();
        }
    }

    static (bool Success, string ErrorMessage) StartHookThreadLocked()
    {
        using var initialized = new ManualResetEventSlim(false);
        var session = new HookWorkerSession();
        bool initOk = false;
        string initError = "";
        int timedOut = 0;

        var thread = new Thread(() =>
        {
            HookThreadLoop(
                session,
                onInitialized: (ok, err) =>
                {
                    if (Volatile.Read(ref timedOut) != 0)
                        return;
                    initOk = ok;
                    initError = err;
                    try { initialized.Set(); } catch (ObjectDisposedException) { }
                });
        })
        {
            IsBackground = true,
            Name = "SistecHubPhysicalInputBlockerThread",
        };
        _workerSession = session;
        _hookThread = thread;
        thread.Start();

        if (!initialized.Wait(3000))
        {
            Volatile.Write(ref timedOut, 1);
            StopLocked();
            return (false, "Tempo limite ao iniciar bloqueio de entrada.");
        }

        if (!initOk)
        {
            StopLocked();
            return (false, initError);
        }

        return (true, "");
    }

    static void RestartAfterDesktopSwitch(HookWorkerSession expectedSession)
    {
        const int maxRetries = 10;
        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            if (expectedSession.StopRequested)
                return;

            bool started = false;
            lock (SyncRoot)
            {
                if (!ReferenceEquals(_workerSession, expectedSession) || expectedSession.StopRequested)
                    return;

                var oldThread = _hookThread;
                if (oldThread is { IsAlive: true } && Thread.CurrentThread != oldThread)
                {
                    oldThread.Join(2000);
                }

                if (!ReferenceEquals(_workerSession, expectedSession) || expectedSession.StopRequested)
                    return;

                _hookThread = null;
                _workerSession = null;

                var (ok, err) = StartHookThreadLocked();
                if (ok)
                {
                    started = true;
                }
                else if (attempt + 1 < maxRetries && !expectedSession.StopRequested)
                {
                    // Restaura o marcador da sessão esperada para permitir novas tentativas enquanto não houver Stop().
                    _workerSession = expectedSession;
                    SistecHub.Core.AppDebugLog.Warn("RemotoInput", $"Tentativa {attempt + 1}/{maxRetries} de reinstalar bloqueio após troca de desktop falhou: {err}");
                }
            }

            if (started || expectedSession.StopRequested)
                return;

            Thread.Sleep(Math.Min(300, 100 + attempt * 50));
        }
    }

    static void StopLocked()
    {
        var threadToJoin = _hookThread;
        var session = _workerSession;

        _hookThread = null;
        _workerSession = null;

        if (session is not null)
        {
            session.StopRequested = true;
            uint threadId = Volatile.Read(ref session.ThreadId);
            if (threadId != 0)
            {
                PostThreadMessage(threadId, WM_QUIT, 0, 0);
            }
        }

        if (threadToJoin is { IsAlive: true } && Thread.CurrentThread != threadToJoin)
        {
            threadToJoin.Join(2000);
        }
    }

    static void HookThreadLoop(HookWorkerSession session, Action<bool, string> onInitialized)
    {
        if (session.StopRequested)
        {
            onInitialized(false, "Bloqueio cancelado antes da inicialização.");
            return;
        }

        // Anexa ao desktop interativo ANTES de criar a fila de mensagens (PeekMessage), pois SetThreadDesktop falha
        // quando a thread já possui fila de mensagens / janelas / hooks em outro desktop (ex.: Winlogon vs Default).
        bool attached = AcessoRemotoScreenCapturer.TryAttachToInteractiveDesktop(force: true, out string? attachedDesktop);
        _hookedDesktopName = attached ? attachedDesktop : null;

        // Cria a fila de mensagens Win32 antes de publicar ThreadId para garantir que PostThreadMessage(WM_QUIT) não se perca.
        PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE);
        Volatile.Write(ref session.ThreadId, GetCurrentThreadId());

        if (session.StopRequested)
        {
            _hookedDesktopName = null;
            onInitialized(false, "Bloqueio cancelado antes da inicialização.");
            return;
        }

        BlockedPhysicalKeys.Clear();
        _blockedMouseButtonsMask = 0;

        _mouseProcDelegate = MouseHookCallback;
        _keyboardProcDelegate = KeyboardHookCallback;

        if (session.StopRequested)
        {
            _mouseProcDelegate = null;
            _keyboardProcDelegate = null;
            _hookedDesktopName = null;
            onInitialized(false, "Bloqueio cancelado antes da inicialização.");
            return;
        }

        if (!InstallHooks(out string error))
        {
            _mouseProcDelegate = null;
            _keyboardProcDelegate = null;
            _hookedDesktopName = null;
            onInitialized(false, error);
            return;
        }

        nint timerId = SetTimer(IntPtr.Zero, 0, 250, IntPtr.Zero);
        onInitialized(true, "");

        bool restartForDesktopSwitch = false;
        try
        {
            if (session.StopRequested)
                return;

            while (!session.StopRequested && GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (session.StopRequested)
                    break;

                if (msg.message == WM_TIMER && ShouldRestartForDesktopSwitch())
                {
                    restartForDesktopSwitch = true;
                    break;
                }

                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (timerId != IntPtr.Zero)
            {
                KillTimer(IntPtr.Zero, timerId);
            }

            UninstallHooks();
            BlockedPhysicalKeys.Clear();
            _blockedMouseButtonsMask = 0;
            _mouseProcDelegate = null;
            _keyboardProcDelegate = null;
            _hookedDesktopName = null;
            AcessoRemotoScreenCapturer.DetachThreadDesktop();
        }

        if (restartForDesktopSwitch && !session.StopRequested)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ => RestartAfterDesktopSwitch(session), null);
        }
    }

    static bool InstallHooks(out string error)
    {
        nint hMod = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProcDelegate!, hMod, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            UninstallHooks();
            error = $"Falha ao instalar bloqueio de mouse (Win32 {err}): {new Win32Exception(err).Message}";
            return false;
        }

        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProcDelegate!, hMod, 0);
        if (_keyboardHook == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            UninstallHooks();
            error = $"Falha ao instalar bloqueio de teclado (Win32 {err}): {new Win32Exception(err).Message}";
            return false;
        }

        error = "";
        return true;
    }

    static void UninstallHooks()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    static bool ShouldRestartForDesktopSwitch()
    {
        bool hooksMissing = _mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero;
        if (hooksMissing)
            return true;

        string? currentDesktop = AcessoRemotoScreenCapturer.GetCurrentInputDesktopName();
        return !string.IsNullOrEmpty(currentDesktop)
            && !string.Equals(currentDesktop, _hookedDesktopName, StringComparison.OrdinalIgnoreCase);
    }

    static nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            bool isInjected = (data.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0
                || data.dwExtraInfo == AcessoRemotoClientPriorityMonitor.RemoteInputMarker;

            if (!isInjected)
            {
                int msg = (int)wParam;
                if (msg is WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP or WM_XBUTTONUP)
                {
                    int btnBit = GetMouseButtonBit(msg, data.mouseData);
                    if (btnBit != 0 && (_blockedMouseButtonsMask & btnBit) != 0)
                    {
                        _blockedMouseButtonsMask &= ~btnBit;
                        return 1;
                    }
                    // Botão pressionado antes de ativar o bloqueio: permite soltar para não ficar preso.
                }
                else
                {
                    int btnBit = GetMouseButtonBit(msg, data.mouseData);
                    if (btnBit != 0)
                    {
                        _blockedMouseButtonsMask |= btnBit;
                    }
                    return 1;
                }
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    static nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool isInjected = (data.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0
                || data.dwExtraInfo == AcessoRemotoClientPriorityMonitor.RemoteInputMarker;

            if (!isInjected)
            {
                int msg = (int)wParam;
                if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    if (BlockedPhysicalKeys.Remove(data.vkCode))
                        return 1;
                    // Tecla pressionada antes de ativar o bloqueio: permite soltar para não ficar presa.
                }
                else
                {
                    if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                    {
                        BlockedPhysicalKeys.Add(data.vkCode);
                    }
                    return 1;
                }
            }
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    static int GetMouseButtonBit(int msg, uint mouseData) => msg switch
    {
        WM_LBUTTONDOWN or WM_LBUTTONUP => 1,
        WM_RBUTTONDOWN or WM_RBUTTONUP => 2,
        WM_MBUTTONDOWN or WM_MBUTTONUP => 4,
        WM_XBUTTONDOWN or WM_XBUTTONUP => ((mouseData >> 16) & 0xFFFF) == 1 ? 8 : 16,
        _ => 0,
    };

    delegate nint HookProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    static extern int GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PeekMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    static extern nint DispatchMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    static extern nint SetTimer(nint hWnd, nint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool KillTimer(nint hWnd, nint uIDEvent);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    static extern nint GetModuleHandle(string? lpModuleName);
}
