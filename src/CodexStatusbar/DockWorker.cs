using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace CodexStatusbar;

// Private point-to-point protocol: no listener, no chat/session identifiers, no log access.
internal readonly record struct DockRequest(long Window, int Generation, bool Resync, bool WalkOnMove);
internal sealed record DockReply(ComposerDockSnapshot Snapshot, bool Walked, bool FastRead, long WalkMs);

internal static class DockProtocol
{
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    public static string Encode<T>(T message) => JsonSerializer.Serialize(message, Options);
    public static T Decode<T>(string line) => JsonSerializer.Deserialize<T>(line, Options)
        ?? throw new InvalidDataException("Empty dock message.");
}

/// <summary>One outstanding request, owned entirely by the tracker thread.</summary>
internal sealed class DockWorkerClient : IDisposable
{
    internal const long PrivateBudget = 128L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private Process? _child;
    private long _nextCheck;

    internal int ProcessId => _child?.Id ?? 0;

    public DockReply Read(DockRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_child is { HasExited: true }) Stop();
        var child = _child ??= StartChild();
        child.StandardInput.WriteLine(DockProtocol.Encode(request));
        var line = child.StandardOutput.ReadLineAsync().WaitAsync(Timeout, token).GetAwaiter().GetResult();
        if (line is null) throw new EndOfStreamException("Dock helper exited.");
        var result = DockProtocol.Decode<DockReply>(line);
        if (Environment.TickCount64 >= _nextCheck)
        {
            _nextCheck = Environment.TickCount64 + 1000;
            RecycleIfNeeded(PrivateBudget);
        }
        return result;
    }

    // Private bytes, not working set: Windows can trim resident pages without freeing the allocations.
    internal void RecycleIfNeeded(long budget)
    {
        if (_child is not { } child) return;
        child.Refresh();
        if (child.HasExited || child.PrivateMemorySize64 >= budget) Stop();
    }

    private static Process StartChild()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No application path.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
        };
        // Support framework-dependent test launches via dotnet CodexStatusbar.dll too.
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        }
        start.ArgumentList.Add("--dock-worker");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the dock helper.");
    }

    public void Stop()
    {
        var child = _child;
        _child = null;
        _nextCheck = 0;
        if (child is null) return;
        using (child)
        {
            try
            {
                // EOF is the normal shutdown. A blocked accessibility call cannot consume EOF.
                try { child.StandardInput.Close(); }
                catch (IOException) { /* The input pipe may already be broken. */ }
                if (!child.WaitForExit(350))
                {
                    child.Kill();
                    child.WaitForExit(1000);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                // The child may already have exited while the pipe was being closed.
            }
            finally
            {
                child.StandardOutput.Dispose();
            }
        }
    }

    public void Dispose() => Stop();
}

internal static class DockWorker
{
    // This entry point runs before tray, mutex, settings, IPC and rollout initialization.
    internal static int Run(int ownerId)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        try
        {
            using var owner = Process.GetProcessById(ownerId);
            // Exit even when a hung accessibility provider prevents reading the parent's EOF.
            owner.Exited += (_, _) => Environment.Exit(0);
            owner.EnableRaisingEvents = true;
            if (owner.HasExited) return 0;
            int result = 0;
            var thread = new Thread(() =>
            {
                try { Serve(); }
                catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
                {
                    result = 1;
                }
            });
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join();
            return result;
        }
        catch (ArgumentException) { return 1; } // Parent already gone.
    }

    private static void Serve()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var reader = new ComposerDockTracker.Reader();
        while (input.ReadLine() is { } line)
        {
            var request = DockProtocol.Decode<DockRequest>(line);
            DockReply reply;
            try
            {
                reply = reader.Read(request);
            }
            catch (Exception error)
            {
                // A UIA node can die between any two property reads.
                reader = new ComposerDockTracker.Reader();
                reply = new DockReply(ComposerDockSnapshot.Empty with { Failure = error.GetType().Name }, false, false, 0);
            }
            output.WriteLine(DockProtocol.Encode(reply));
        }
    }
}
