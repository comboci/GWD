using System.Diagnostics;
using System.Text;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.Cli;

/// <summary>A best-effort read-only observer. It never starts or cancels an operation.</summary>
internal sealed class CliVisualSession : IDisposable
{
    private readonly TextWriter original;
    private readonly StreamWriter log;
    private readonly object gate = new();
    private bool disposed;

    private CliVisualSession(string path)
    {
        original = Console.Error;
        log = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush = true };
    }

    public static CliVisualSession? TryStart(string project, string mode, bool dryRun)
    {
        CliVisualSession? session = null;
        try
        {
            var id = Guid.NewGuid();
            var path = CliRunLog.PathFor(new AppDataService(), id);
            session = new CliVisualSession(path);
            session.Record($"[CLI START] {DateTimeOffset.Now:O} | Project: {project} | Mode: {mode} | Dry run: {dryRun}");
            session.Record("This window observes the command prompt; closing it will not cancel the CLI.");
            Console.SetError(TextWriter.Synchronized(new Mirror(session)));
            Console.Error.WriteLine("[CLI MONITOR] " + path);
            var gui = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "GenericWeb.DeploymentManager.exe"));
            if (!File.Exists(gui)) throw new FileNotFoundException("Matching versioned GUI missing.");
            // Shell execution does not pass the redirected CLI stdout/stderr handles to the viewer.
            var info = new ProcessStartInfo(gui) { UseShellExecute = true };
            info.ArgumentList.Add("--watch-cli-run");
            info.ArgumentList.Add(id.ToString("N"));
            using var child = Process.Start(info) ?? throw new IOException("GUI monitor could not be launched.");
            return session;
        }
        catch (Exception ex)
        {
            var warning = "[CLI MONITOR] Observer unavailable: " + SecretRedactor.Redact(ex.Message);
            if (session is not null)
            {
                session.Record(warning);
                session.original.WriteLine(warning);
                return session;
            }
            Console.Error.WriteLine(warning);
            return null;
        }
    }

    private void Record(string? value)
    {
        lock (gate)
        {
            if (disposed) return;
            try { log.WriteLine(SecretRedactor.Redact(value ?? "")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            { /* Log/viewer failure must not mask the deployment outcome. */ }
        }
    }

    public void Complete(bool success, int exitCode, double seconds, IEnumerable<string> errors)
    {
        foreach (var error in errors.Take(5))
        {
            var first = error.Split('\n')[0].Trim();
            Record("[CLI ERROR] " + first[..Math.Min(first.Length, 2000)]);
        }
        // DurationSeconds is already rounded to milliseconds by the CLI result contract.
        var minutes = Math.Floor(seconds / 60);
        var remainder = seconds - minutes * 60;
        Record(FormattableString.Invariant($"[CLI RESULT] {(success ? "SUCCESS" : "FAILED")} | exit code {exitCode} | {seconds:F3} seconds ({minutes:0} min {remainder:F3} sec)"));
    }

    public void Dispose()
    {
        Console.SetError(original);
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            try { log.Dispose(); } catch (IOException) { }
        }
    }

    private sealed class Mirror(CliVisualSession owner) : TextWriter
    {
        public override Encoding Encoding => owner.original.Encoding;
        public override void Write(char value) => owner.original.Write(value);
        public override void Write(string? value) => owner.original.Write(value);
        public override void WriteLine(string? value)
        {
            owner.original.WriteLine(value);
            owner.Record(value);
        }
        public override void Flush() => owner.original.Flush();
    }
}
