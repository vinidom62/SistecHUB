using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using SistecHub.Modulos.AcessoRemoto;

namespace SistecHub.Tests;

internal static class WpfTestThread
{
    private static readonly object Sync = new();
    private static Dispatcher? _dispatcher;

    [ModuleInitializer]
    internal static void InitializeTestAssembly()
    {
        AcessoRemotoLogService.SuppressSending = true;
    }

    public static Dispatcher EnsureDispatcher()
    {
        lock (Sync)
        {
            if (_dispatcher != null && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                return _dispatcher;

            using var ready = new ManualResetEventSlim(false);
            Dispatcher? created = null;
            var t = new Thread(() =>
            {
                if (System.Windows.Application.Current == null)
                {
                    new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                }
                SistecHub.UI.AppThemeManager.Initialize();
                created = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "SistecHubWpfTestStaThread",
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.Wait();
            _dispatcher = created!;
            return _dispatcher;
        }
    }
}
