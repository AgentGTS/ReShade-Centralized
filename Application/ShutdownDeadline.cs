using System.Runtime.InteropServices;

namespace ReShadeCentralized;

internal sealed class ShutdownDeadline(int exitCode = 2) : IDisposable {
    private readonly object gate = new();
    private System.Threading.Timer? timer;
    private bool disposed;

    internal void Request() {
        lock (gate) {
            if (disposed)
                return;

            if (timer != null)
                ProcessTermination.Exit(exitCode);

            // A UI timer could never fire if the window thread stalls during shutdown.
            timer = new System.Threading.Timer(_ => {
                lock (gate) {
                    if (!disposed)
                        ProcessTermination.Exit(exitCode);
                }
            }, null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose() {
        lock (gate) {
            disposed = true;
            timer?.Dispose();
        }
    }
}

internal static class ProcessTermination {
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    internal static void Exit(int exitCode) {
        // The pseudo-handle always identifies this process; this path cannot target another application.
        // Bypass managed shutdown callbacks, which may themselves be the cause of a fatal shutdown stall.
        TerminateProcess(GetCurrentProcess(), unchecked((uint)exitCode));
        Environment.FailFast("Windows could not terminate ReShade Centralized after an exit request.");
    }
}
