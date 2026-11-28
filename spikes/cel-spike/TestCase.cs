namespace AgentOS.Spikes.Cel;

/// <summary>
/// A small, hand-written set of CEL expressions representative of the categories in the
/// official cel-spec "simple" conformance suite (arithmetic, string, list/map, macros,
/// comparisons, ternary). This is NOT the official conformance suite — that suite requires
/// a gRPC ConformanceService plus Go/Bazel tooling to drive (see ADR-0035 sources) — but it
/// exercises the same feature categories and is enough for a same-day .NET spike signal.
/// </summary>
public sealed record CelTestCase(string Category, string Expr, Dictionary<string, object?> Vars, object Expected);

public static class TestSuite
{
    public static readonly CelTestCase[] Cases =
    [
        new("arithmetic", "1 + 2 * 3", new(), 7L),
        new("arithmetic", "10 / 3", new(), 3L),
        new("arithmetic", "2.5 + 1.5", new(), 4.0),
        new("comparison", "5 > 3 && 2 < 4", new(), true),
        new("comparison", "x >= 1", new() { ["x"] = 1L }, true),
        new("string", "'hello ' + 'world'", new(), "hello world"),
        new("string", "size('hello')", new(), 5L),
        new("string", "'hello'.contains('ell')", new(), true),
        new("string", "'hello'.startsWith('he')", new(), true),
        new("list", "size([1, 2, 3])", new(), 3L),
        new("list", "[1, 2, 3][1]", new(), 2L),
        new("list", "3 in [1, 2, 3]", new(), true),
        new("macro", "[1, 2, 3].all(x, x > 0)", new(), true),
        new("macro", "[1, 2, 3].exists(x, x == 2)", new(), true),
        new("macro", "[1, 2, 3].map(x, x * 2) == [2, 4, 6]", new(), true),
        new("macro", "[1, 2, 3].filter(x, x > 1) == [2, 3]", new(), true),
        new("ternary", "x > 0 ? 'pos' : 'nonpos'", new() { ["x"] = 5L }, "pos"),
        new("field", "claims.size() >= 3", new() { ["claims"] = new List<object> { 1L, 2L, 3L } }, true),
    ];
}
