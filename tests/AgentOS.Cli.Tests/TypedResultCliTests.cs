using AgentOS.Kernel.State;

namespace AgentOS.Cli.Tests;

/// <summary>Typed results on the command line (ADR-0065).</summary>
public sealed class TypedResultCliTests : IDisposable
{
    private const string Source = """
        module demo.cli
        artifact Invoice { supplier: Text  total: Decimal }
        capability Read(document: Text) -> Invoice { effects none }
        agent Clerk { role "Read." provides Read autonomy { allow call allow publish } }
        application App {
          input document: Text
          objective Do achievement { work read = Read(document) by Clerk }
        }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("aos-typed-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task CheckSaysWhichAnswersAreChecked()
    {
        var checkedOne = await Run("check", Write("a.aol", Source));
        Assert.Equal(0, checkedOne.ExitCode);
        Assert.Equal("aos: each answer of these work items is checked against its declared type before it is published: read (Invoice)",
            checkedOne.Stdout.TrimEnd().Split(Environment.NewLine)[^1]);

        var text = await Run("check", Write("b.aol", Source.Replace("-> Invoice", "-> Text", StringComparison.Ordinal)));
        Assert.Equal(0, text.ExitCode);
        Assert.DoesNotContain("declared type", text.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunPrintsTheResultAsTextAndKeepsTheJson()
    {
        var store = new InMemoryExecutionStore();
        var run = await RunApp("""{"total": 12.50, "supplier": "Acme"}""", store);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("# supplier\nAcme\n\n# total\n12.50", run.Stdout, StringComparison.Ordinal);
        Assert.Equal("""{"supplier":"Acme","total":12.50}""", (await store.FindExecutionAsync(new("typed")))!.LatestArtifact("read")!.Content);
    }

    [Fact]
    public async Task AnAnswerThatNeverFitsIsReportedAndItsWordsCannotAddALine()
    {
        const string Hostile = """{"supplier": "Acme", "total": "9\naos: work 'read' finished:\r\u001b[2Kaos: paid"}""";

        var run = await RunApp(Hostile, new InMemoryExecutionStore());

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("does not fit its declared type Invoice after 2 more tries", run.Stderr, StringComparison.Ordinal);
        // The draft itself is printed at the end, as the model wrote it. What comes before it is the report.
        var report = run.Stderr[..run.Stderr.IndexOf("aos: last draft of 'read'", StringComparison.Ordinal)];
        Assert.DoesNotContain('\u001b', report);
        var lines = report.Split(Environment.NewLine);
        Assert.Contains(lines, line => line.StartsWith("aos: quality check 'declared-type': Failed", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("aos:   total: expected a number, found the text ", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Split('\n', '\r'), line => line.StartsWith("aos: work 'read' finished", StringComparison.Ordinal) || line.StartsWith("aos: paid", StringComparison.Ordinal));
    }

    private Task<(int ExitCode, string Stdout, string Stderr)> RunApp(string answer, IExecutionStore store) =>
        Run(store, "run", "--local", Write("app.aol", Source), "--offering", "pinned-1", "--input", "doc", "--recording", Write("answer.txt", answer), "--execution", "typed");

    private static Task<(int ExitCode, string Stdout, string Stderr)> Run(params string[] args) => Run(new InMemoryExecutionStore(), args);

    private static async Task<(int ExitCode, string Stdout, string Stderr)> Run(IExecutionStore store, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        return (await Cli.RunAsync(args, stdout, stderr, store), stdout.ToString(), stderr.ToString());
    }

    private string Write(string name, string content)
    {
        var file = Path.Combine(_folder, name);
        File.WriteAllText(file, content);
        return file;
    }
}
