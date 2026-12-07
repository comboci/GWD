using System.Diagnostics;

namespace GenericWeb.DeploymentManager.Services;

// Supplemental diagnostics only: never replace deployment journal stages or
// weaken a safety gate. Nested scopes report inclusive elapsed wall time.
internal sealed class ActivationPreparationTrace : IDisposable
{
    private readonly Action<string> _report;
    private readonly string _scope;
    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly Stopwatch _phaseWatch = Stopwatch.StartNew();
    private string _phase;
    private bool _finished;

    internal ActivationPreparationTrace(Action<string> report, string scope, string first)
    {
        _report = report; _scope = scope; _phase = first;
        Emit(first, "RUNNING", 0);
    }

    private void Emit(string phase, string state, long elapsed)
    {
        try { _report($"[PERF][{_scope}] phase={phase}; state={state}; elapsed_ms={elapsed}"); }
        catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Activation timing diagnostics"); } catch { } }
    }

    internal void Next(string next)
    {
        Emit(_phase, "PASS", _phaseWatch.ElapsedMilliseconds);
        _phase = next;
        _phaseWatch.Restart();
        Emit(next, "RUNNING", 0);
    }

    internal void Complete() => Finish("PASS");

    private void Finish(string state)
    {
        if (_finished) return;
        _finished = true;
        _phaseWatch.Stop(); _total.Stop();
        Emit(_phase, state, _phaseWatch.ElapsedMilliseconds);
        Emit("TOTAL", state, _total.ElapsedMilliseconds);
    }

    public void Dispose() => Finish("INCOMPLETE");
}
