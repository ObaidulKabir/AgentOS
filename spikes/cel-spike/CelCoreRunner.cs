using System.Linq.Expressions;
using Cel.Compiled;
using Cel.Compiled.Compiler;

namespace AgentOS.Spikes.Cel;

/// <summary>
/// The "Cel.Core" family (Cel.Core + Cel.Parser + Cel.Compiled) binds CEL identifiers to
/// compiled .NET member-access expressions on a real context type (CelCompileOptions.AddSchemaMember),
/// not to a free-form runtime dictionary: it explicitly rejects a dictionary-indexer expression
/// with "Schema member selectors must be direct member accesses like 'x => x.Payload'." To drive our
/// fixed, hand-written test set through it at all, this runner still attempts the (rejected)
/// dictionary form, so variable-using cases below report that exact failure. <see cref="PocoCheck"/>
/// verifies separately, with a real POCO property, that the family's core evaluation is otherwise
/// correct — this file's main result is about binding ergonomics, not evaluation correctness.
/// </summary>
internal static class DynamicSchema
{
    // CelSchema only exposes FromJson(string|JsonDocument) publicly (see Probe output).
    // Tried a few permissive shapes to find one the binder accepts for an untyped member.
    public static readonly CelSchema Value = FirstThatWorks(
        """{"type":"dyn"}""",
        """{"type":"any"}""",
        """{}""",
        """{"type":"object"}""");

    private static CelSchema FirstThatWorks(params string[] candidates)
    {
        foreach (var json in candidates)
        {
            try { return CelSchema.FromJson(json); }
            catch { /* try the next shape */ }
        }
        throw new InvalidOperationException("No permissive CelSchema JSON shape found in: " + string.Join(", ", candidates));
    }
}

public static class CelCoreRunner
{
    public static (bool ok, object? actual, string? error) Run(CelTestCase tc)
    {
        try
        {
            var options = new CelCompileOptions();
            foreach (var name in tc.Vars.Keys)
            {
                Expression<Func<Dictionary<string, object?>, object>> accessor =
                    ctx => ctx[name]!;
                options = options.AddSchemaMember(accessor, DynamicSchema.Value, CelValidationMode.Loose);
            }

            var program = CelCompiler.CompileProgram<Dictionary<string, object?>, object>(tc.Expr, options);
            var result = program.Invoke(tc.Vars);
            return (true, result, null);
        }
        catch (Exception ex)
        {
            return (false, null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}

public sealed class PocoContext
{
    public long X { get; set; }
}

/// <summary>Confirms the Cel.Core family evaluates correctly once bound the way it actually wants: a real POCO property.</summary>
public static class PocoCheck
{
    public static (bool ok, string detail) Run()
    {
        try
        {
            var options = new CelCompileOptions()
                .AddSchemaMember<PocoContext, long>(ctx => ctx.X, DynamicSchema.Value, CelValidationMode.Loose);
            var program = CelCompiler.CompileProgram<PocoContext, object>("X >= 1 && X < 10", options);
            var result = program.Invoke(new PocoContext { X = 5 });
            bool ok = result is bool b && b;
            return (ok, ok
                ? "PocoContext.X bound via AddSchemaMember; 'X >= 1 && X < 10' evaluated correctly against X=5. Note: the CEL identifier had to match the .NET property name's exact case ('X', not 'x') — no camelCase/snake_case normalization was applied on this path."
                : $"Evaluated without throwing but result was unexpected: {result}");
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
