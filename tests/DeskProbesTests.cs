using Jellyfin.Plugin.RemoteAdminDesk;

internal static class DeskProbesTests
{
    public static async Task Run()
    {
        var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        var busy = false;
        try { await DeskProbes.Run(gate, TimeSpan.FromSeconds(1), _ => 1, CancellationToken.None); }
        catch (DeskProbeBusyException) { busy = true; }
        Check(busy, "A probe without waitForSlot should report busy while the gate is held.");

        var waiting = DeskProbes.Run(gate, TimeSpan.FromSeconds(3), _ => 7, CancellationToken.None, waitForSlot: true);
        await Task.Delay(200);
        Check(!waiting.IsCompleted, "A waiting probe should not run while the gate is held.");
        gate.Release();
        Check(await waiting == 7, "A waiting probe should run once the gate is released.");

        await gate.WaitAsync();
        busy = false;
        try { await DeskProbes.Run(gate, TimeSpan.FromMilliseconds(300), _ => 1, CancellationToken.None, waitForSlot: true); }
        catch (DeskProbeBusyException) { busy = true; }
        gate.Release();
        Check(busy, "A waiting probe should still give up (busy) after its timeout.");

        Check(DiagnosticsController.WaitsForSlot(DeskProbes.StateGate), "State-file reads should wait for the state gate.");
        Check(!DiagnosticsController.WaitsForSlot(DeskProbes.StorageGate) && !DiagnosticsController.WaitsForSlot(DeskProbes.LogsGate),
            "Storage and log probes should keep their busy (429) behaviour.");
        Console.WriteLine("State-gate reads wait briefly instead of 429; storage/log probes still report busy; timeouts still apply passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
