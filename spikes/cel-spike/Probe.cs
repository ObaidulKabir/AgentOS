using System.Reflection;

namespace AgentOS.Spikes.Cel;

/// <summary>Reflection probe used while writing the adapters, kept for re-use if candidates are upgraded.</summary>
public static class Probe
{
    public static void Run()
    {
        var nuget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");
        foreach (var asmPath in new[]
        {
            Path.Combine(nuget, "celly/1.2.1/lib/net8.0/Celly.dll"),
            Path.Combine(nuget, "cel/0.3.3/lib/net8.0/Cel.dll"),
            Path.Combine(nuget, "cel.core/1.0.3/lib/net10.0/Cel.Core.dll"),
            Path.Combine(nuget, "cel.parser/1.0.3/lib/net10.0/Cel.Parser.dll"),
            Path.Combine(nuget, "cel.compiled/0.0.10/lib/net10.0/Cel.Compiled.dll"),
        })
        {
            Console.WriteLine($"=== {Path.GetFileName(asmPath)} ===");
            try
            {
                var asm = Assembly.LoadFrom(asmPath);
                foreach (var t in asm.GetExportedTypes().OrderBy(t => t.FullName))
                {
                    if (!t.IsPublic) continue;
                    Console.WriteLine($"  type {t.FullName}");
                    if (t.IsEnum)
                        Console.WriteLine($"    enum values: {string.Join(", ", Enum.GetNames(t))}");
                    foreach (var c in t.GetConstructors())
                        Console.WriteLine($"    ctor {c} ({string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}{(p.HasDefaultValue ? "=" + (p.DefaultValue ?? "null") : "")}"))})");
                    foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsSpecialName) continue;
                        Console.WriteLine($"    {m} ({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}{(p.HasDefaultValue ? "=" + (p.DefaultValue ?? "null") : "")}"))})");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FAILED TO LOAD: {ex.Message}");
            }
        }
    }
}
