using System.Diagnostics;

namespace CodexStatusbar;

internal static partial class SelfTest
{
    private static void RunWorkerChecks(ComposerDockSnapshot context)
    {
        var original = new DockReply(context with { IsOffscreen = true }, true, false, 15);
        var copy = DockProtocol.Decode<DockReply>(DockProtocol.Encode(original));
        Check("worker preserves offscreen state and geometry", copy == original, true);
        Check("an offscreen worker result is never visible", copy.Snapshot.HasReference, false);

        var query = new DockRequest(0, 1, false, true);
        using var worker = new DockWorkerClient();
        Check("no helper is started before a request", worker.ProcessId, 0);
        Check("no host means no anchor", worker.Read(query, default).Snapshot.HasReference, false);
        int pid = worker.ProcessId;
        Check("only the child owns UI Automation", pid > 0 && pid != Environment.ProcessId, true);
        worker.Read(query, default);
        Check("a healthy worker is reused", worker.ProcessId, pid);

        // Exercise retirement with the real private-commit measurement and a tiny test budget.
        using var first = Process.GetProcessById(pid);
        worker.RecycleIfNeeded(1);
        Check("the retired child exits", first.WaitForExit(3000), true);
        Check("a new request recovers after retirement", worker.Read(query, default).Snapshot.HasReference, false);
        Check("retirement does not relaunch the main process", worker.ProcessId != pid, true);
        using var interrupted = Process.GetProcessById(worker.ProcessId);
        interrupted.Kill();
        Check("the test helper was interrupted", interrupted.WaitForExit(3000), true);
        worker.Read(query, default);
        Check("unexpected exit only replaces the helper",
            worker.ProcessId > 0 && worker.ProcessId != interrupted.Id, true);
        using var replacement = Process.GetProcessById(worker.ProcessId);
        worker.Stop();
        worker.Stop();
        Check("worker shutdown is idempotent", worker.ProcessId, 0);
        Check("disposal closes the helper", replacement.WaitForExit(3000), true);

        var contextOnly = new DockReply(context, true, false, 1);
        using var tracker = new ComposerDockTracker(() => new IntPtr(context.WindowHandle));
        tracker.ObserveThread("old");
        int stale = tracker.Generation;
        tracker.ObserveThread("new");
        tracker.Accept(contextOnly, stale);
        Check("a late reply cannot refresh visibility", tracker.HasVisibleContext(context.WindowHandle), false);
        tracker.Accept(contextOnly, tracker.Generation);
        Check("a current reply restores the anchor", tracker.HasVisibleContext(context.WindowHandle), true);
        tracker.Accept(new DockReply(ComposerDockSnapshot.Empty, false, false, 0), tracker.Generation);
        Check("a missing control hides the overlay", tracker.HasVisibleContext(context.WindowHandle), false);
    }
}
