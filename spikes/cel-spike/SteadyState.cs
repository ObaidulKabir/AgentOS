using System.Diagnostics;
using Cel.Compiled;
using Cel.Compiled.Compiler;

namespace AgentOS.Spikes.Cel;

/// <summary>
/// Compile-once, evaluate-many benchmark: the number that actually matters against
/// ADR-0035's 50 µs p99 admission-evaluation target, as opposed to Program.cs's
/// cold per-call (parse+compile+eval) throughput loop.
/// </summary>
public static class SteadyState
{
    private const int Iterations = 200_000;
    private static readonly Dictionary<string, object?> Vars = new() { ["x"] = 5L };

    public static double CellyMicrosPerEval()
    {
        var env = Celly.CelEnv.Create(new Celly.CelEnvSettings());
        var program = env.Compile("x >= 1 && x < 10");
        program.Eval(Vars); // warm up
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++) program.Eval(Vars);
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds / Iterations;
    }

    public static double TelusMicrosPerEval()
    {
        var env = new global::Cel.CelEnvironment(null, null);
        var program = env.Compile("x >= 1 && x < 10");
        program.Invoke(Vars); // warm up
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++) program.Invoke(Vars);
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds / Iterations;
    }

    public static double CelCoreFamilyMicrosPerEval()
    {
        var options = new CelCompileOptions()
            .AddSchemaMember<PocoContext, long>(ctx => ctx.X, DynamicSchema.Value, CelValidationMode.Loose);
        var program = CelCompiler.CompileProgram<PocoContext, object>("X >= 1 && X < 10", options);
        var ctx = new PocoContext { X = 5 };
        program.Invoke(ctx); // warm up
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++) program.Invoke(ctx);
        sw.Stop();
        return sw.Elapsed.TotalMicroseconds / Iterations;
    }
}
