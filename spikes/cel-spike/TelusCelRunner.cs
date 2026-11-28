namespace AgentOS.Spikes.Cel;

public static class TelusCelRunner
{
    public static (bool ok, object? actual, string? error) Run(CelTestCase tc)
    {
        try
        {
            var env = new global::Cel.CelEnvironment(null, null);
            var program = env.Compile(tc.Expr);
            var result = program.Invoke(tc.Vars);
            return (true, result, null);
        }
        catch (Exception ex)
        {
            return (false, null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
