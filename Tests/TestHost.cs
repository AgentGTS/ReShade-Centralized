using System.Runtime.InteropServices;

[assembly: Parallelize(Scope = ExecutionScope.ClassLevel)]

namespace ReShadeCentralized.Tests;

[TestClass]
public sealed class TestHost {
    private const uint SemFailCriticalErrors = 0x0001;
    private const uint SemNoGpFaultErrorBox = 0x0002;
    private const uint WerAlwaysShowUi = 0x0010;
    private const uint WerNoUi = 0x0020;

    private static uint originalMode;
    private static uint originalFlags;

    // MSTest reports ordinary exceptions. Keep Windows from waiting for a desktop response
    // if an exception escapes the test runner itself.
    [AssemblyInitialize]
    public static void Initialize(TestContext context) {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: false);
        originalMode = GetErrorMode();
        SetErrorMode(originalMode | SemFailCriticalErrors | SemNoGpFaultErrorBox);
        Marshal.ThrowExceptionForHR(WerGetFlags(GetCurrentProcess(), out originalFlags));
        Marshal.ThrowExceptionForHR(WerSetFlags((originalFlags & ~WerAlwaysShowUi) | WerNoUi));
    }

    [AssemblyCleanup]
    public static void Cleanup() {
        SetErrorMode(originalMode);
        Marshal.ThrowExceptionForHR(WerSetFlags(originalFlags));
    }

    [TestMethod]
    public void TestProcessDisablesWindowsCrashPrompts() {
        // The runner can change the process-wide error mode after initialization.
        // Check the Windows Error Reporting UI policy directly.
        Marshal.ThrowExceptionForHR(WerGetFlags(GetCurrentProcess(), out uint flags));
        Assert.AreEqual(WerNoUi, flags & (WerNoUi | WerAlwaysShowUi));
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern int WerGetFlags(nint process, out uint flags);

    [DllImport("kernel32.dll")]
    private static extern int WerSetFlags(uint flags);
}
