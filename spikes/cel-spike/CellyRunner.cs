using Celly;

namespace AgentOS.Spikes.Cel;

public static class CellyRunner
{
    public static (bool ok, object? actual, string? error) Run(CelTestCase tc)
    {
        try
        {
            var env = CelEnv.Create(new CelEnvSettings());
            var program = env.Compile(tc.Expr);
            var result = program.Eval(tc.Vars);
            return (true, result.ToNative(), null);
        }
        catch (Exception ex)
        {
            return (false, null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
