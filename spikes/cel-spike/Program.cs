// CEL candidate evaluation spike for ADR-0035.
// Usage: dotnet run -- [probe|run]
using System.Diagnostics;
using AgentOS.Spikes.Cel;

if (args.Length > 0 && args[0] == "probe")
{
    Probe.Run();
    return 0;
}

var candidates = new (string Name, Func<CelTestCase, (bool ok, object? actual, string? error)> Run)[]
{
    ("Celly", CellyRunner.Run),
    ("TELUS Cel", TelusCelRunner.Run),
    ("Cel.Core family", CelCoreRunner.Run),
};

var reportLines = new List<string>
{
    "# CEL candidate spike — results",
    "",
    $"Run at: {DateTime.UtcNow:O}",
    "",
    "Representative subset of CEL feature categories (not the official cel-spec conformance suite — see ADR-0035).",
    "",
};

foreach (var (name, run) in candidates)
{
    Console.WriteLine($"=== {name} ===");
    reportLines.Add($"## {name}");
    reportLines.Add("");
    reportLines.Add("| Category | Expr | Expected | Actual | Match | Error |");
    reportLines.Add("|---|---|---|---|---|---|");

    int pass = 0, fail = 0;
    var sw = Stopwatch.StartNew();
    foreach (var tc in TestSuite.Cases)
    {
        var (ok, actual, error) = run(tc);
        bool match = ok && ValuesMatch(tc.Expected, actual);
        if (match) pass++; else fail++;

        var actualStr = ok ? $"{Describe(actual)} ({actual?.GetType().Name ?? "null"})" : "(threw)";
        Console.WriteLine($"  [{(match ? "PASS" : "FAIL")}] {tc.Category,-10} {tc.Expr,-45} expected={Describe(tc.Expected)} actual={actualStr}{(error is null ? "" : "  " + error)}");
        reportLines.Add($"| {tc.Category} | `{Escape(tc.Expr)}` | {Describe(tc.Expected)} | {actualStr} | {(match ? "✅" : "❌")} | {error ?? ""} |");
    }
    sw.Stop();

    // Rough throughput signal: re-run the arithmetic/comparison cases many times.
    var hotCases = TestSuite.Cases.Where(c => c.Category is "arithmetic" or "comparison").ToArray();
    const int iterations = 2000;
    var swHot = Stopwatch.StartNew();
    foreach (var tc in hotCases)
        for (int i = 0; i < iterations; i++)
            run(tc);
    swHot.Stop();
    double perEvalMicros = hotCases.Length == 0 ? 0 : swHot.Elapsed.TotalMicroseconds / (hotCases.Length * iterations);

    Console.WriteLine($"  -> {pass}/{pass + fail} passed. Approx {perEvalMicros:F1} µs/eval over {hotCases.Length * iterations} evals (includes re-parse/re-compile per call in this harness; not a steady-state benchmark).");
    Console.WriteLine();

    reportLines.Add("");
    reportLines.Add($"**Result:** {pass}/{pass + fail} passed. Approx **{perEvalMicros:F1} µs/eval** over {hotCases.Length * iterations} evals (harness re-parses and re-compiles each call — this measures cold per-call cost, not a tuned steady-state program; see note below).");
    reportLines.Add("");
}

reportLines.Add("## Steady-state throughput (compile once, evaluate many)");
reportLines.Add("");
reportLines.Add("This is the number that matters against ADR-0035's 50 µs p99 admission-evaluation target: a compiled policy bundle is evaluated repeatedly, not re-parsed per call.");
reportLines.Add("");
reportLines.Add("| Candidate | µs/eval (steady-state) | Meets 50 µs target |");
reportLines.Add("|---|---|---|");
foreach (var (name, fn) in new (string, Func<double>)[]
         {
             ("Celly", SteadyState.CellyMicrosPerEval),
             ("TELUS Cel", SteadyState.TelusMicrosPerEval),
             ("Cel.Core family", SteadyState.CelCoreFamilyMicrosPerEval),
         })
{
    var us = fn();
    Console.WriteLine($"[steady-state] {name}: {us:F2} µs/eval");
    reportLines.Add($"| {name} | {us:F2} | {(us < 50 ? "✅" : "❌")} |");
}
reportLines.Add("");

var (pocoOk, pocoDetail) = PocoCheck.Run();
Console.WriteLine($"[Cel.Core family / real POCO binding] {(pocoOk ? "OK" : "FAILED")}: {pocoDetail}");
reportLines.Add("## Cel.Core family: binding fairness check");
reportLines.Add("");
reportLines.Add($"Bound the way the library actually wants (a real POCO property, not a dictionary): **{(pocoOk ? "✅ worked" : "❌ failed")}**. {pocoDetail}");
reportLines.Add("");

reportLines.Add("## Notes");
reportLines.Add("");
reportLines.Add("- This harness recompiles the expression on every iteration of the throughput loop. A real admission path (ADR-0004) would compile once per policy bundle and evaluate many times, which is cheaper and is the number that actually matters for the 50 µs p99 target in ADR-0035's spike criteria. This number is a conservative upper bound, not the final admission-latency measurement.");
reportLines.Add("- \"Cel.Core family\" required per-test-case schema wiring (see CelCoreRunner.cs) because it binds variables to compiled member-access expressions rather than a free-form dictionary. That is a real ergonomic and API-shape difference worth weighing against Celly's and TELUS Cel's plain-dictionary binding.");
reportLines.Add("- None of these candidates were run against the official cel-spec conformance test suite in this spike (that requires a gRPC ConformanceService plus Go/Bazel tooling). The pass/fail numbers above are against the hand-written subset in TestCase.cs only.");

File.WriteAllLines("REPORT.md", reportLines);
Console.WriteLine("Wrote REPORT.md");
return 0;

static bool ValuesMatch(object expected, object? actual)
{
    // Numeric comparison is widened on purpose: this spike checks CEL evaluation
    // *semantics*, not each candidate's exact CLR return type. Differing CLR numeric
    // types (int vs long, float vs double) are recorded in the report's "actual" column
    // instead, because that is a real fidelity difference AOL's quantity types (ADR-0012)
    // will have to normalize regardless of which CEL implementation is chosen.
    if (actual is null) return false;
    if (IsNumeric(expected) && IsNumeric(actual))
        return Math.Abs(Convert.ToDouble(expected) - Convert.ToDouble(actual)) < 1e-9;
    if (expected is bool eb && actual is bool ab) return eb == ab;
    if (expected is string es && actual is string asr) return es == asr;
    return Equals(expected, actual);
}

static bool IsNumeric(object v) => v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

static string Describe(object? v) => v switch
{
    null => "null",
    string s => $"\"{s}\"",
    bool b => b ? "true" : "false",
    System.Collections.IEnumerable e and not string =>
        "[" + string.Join(", ", e.Cast<object>().Select(Describe)) + "]",
    _ => v.ToString() ?? "null",
};

static string Escape(string s) => s.Replace("|", "\\|");
