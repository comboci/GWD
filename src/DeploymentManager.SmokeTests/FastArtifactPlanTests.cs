using System.Reflection;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class FastArtifactPlanTests
{
    internal static void Run()
    {
        var owner = typeof(DeploymentService);
        var proofType = owner.GetNestedType("FastProof", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing FastProof");
        var choose = owner.GetMethod("ChooseFastPlan", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing plan selector");
        object Proof(string all = "all", string backend = "backend", string deps = "deps",
            string scope = "scope", string tools = "tools", string version = "V1", string? output = null,
            string incoming = "incoming", string frontend = "src/Api/ClientApp")
            => Activator.CreateInstance(proofType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null, args: [incoming, all, backend, deps, scope, tools, version, frontend, output], culture: null)!;
        void Check(object old, object next, int expected, string name)
        {
            var actual = (int)choose.Invoke(null, [old, next])!;
            if (actual != expected) throw new InvalidOperationException(name + ": " + actual);
            Console.WriteLine("PASS: " + name);
        }
        Check(Proof(), Proof(), 1, "same complete input and tools reuses artifact");
        Check(Proof(), Proof(incoming: "new Git checkout"), 1, "incoming folder change alone is not code change");
        Check(Proof(), Proof(all: "different"), 0, "frontend change without contract falls back");
        Check(Proof(output: "dist"), Proof(all: "different", output: "dist"), 2, "independent frontend-only build");
        Check(Proof(output: "dist"), Proof(all: "different", backend: "changed", output: "dist"), 0, "new backend feature rebuilds");
        Check(Proof(output: "dist"), Proof(all: "different", deps: "changed", output: "dist"), 0, "dependency change rebuilds");
        Check(Proof(output: "dist"), Proof(all: "different", version: "V2", output: "dist"), 0, "version change rebuilds");
        Check(Proof(), Proof(scope: "different"), 0, "target or settings change rebuilds");
        Check(Proof(), Proof(tools: "different"), 0, "toolchain change rebuilds");
        Check(Proof(), Proof(frontend: "another"), 0, "frontend root change rebuilds");
        Check(Proof(output: "dist"), Proof(all: "different", output: "out"), 0, "changed output declaration rebuilds");
        Console.WriteLine("11 plan decisions; no real IIS, build, or production data touched.");
    }
}
