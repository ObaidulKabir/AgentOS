using System.Globalization;
using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Agent.Quality;
using AgentOS.Gateways.Inference;
using AgentOS.Runtime.Services;

namespace AgentOS.Cli;

internal static class CalibrateCommand
{
    private static readonly JsonSerializerOptions GoldJson = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
    };

    private sealed record GoldCase(string Subject, Dictionary<string, string> Inputs, bool ExpectedPass);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellation)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length || args[i] is not ("--evaluator" or "--gold" or "--judge" or "--recording" or "--providers" or "-o")
                || string.IsNullOrWhiteSpace(args[i + 1]) || !options.TryAdd(args[i], args[i + 1]))
            {
                error.WriteLine($"aos: invalid calibrate option '{args[i]}'");
                return 2;
            }
        }

        if (args.Length == 0 || !options.TryGetValue("--evaluator", out var evaluator) || !options.TryGetValue("--gold", out var gold)
            || !options.TryGetValue("--judge", out var offering) || !options.TryGetValue("-o", out var destination)
            || options.ContainsKey("--recording") == options.ContainsKey("--providers"))
        {
            error.WriteLine("aos: calibrate needs <file.aol>, --evaluator, --gold, --judge, -o, and exactly one of --recording or --providers");
            return 2;
        }

        try
        {
            var fullDestination = Path.GetFullPath(destination);
            if (File.Exists(fullDestination) || !Directory.Exists(Path.GetDirectoryName(fullDestination)))
                throw new ArgumentException("the record needs a new path in an existing directory");

            var source = await File.ReadAllTextAsync(args[0], cancellation).ConfigureAwait(false);
            var compile = Deployment.Compile(source, new TenantId("local"), new Principal(new PrincipalId("aos-local"), CommandOrigin.System), []);
            if (compile.Deployment is not { } deployment)
            {
                foreach (var diagnostic in compile.Diagnostics.Diagnostics)
                    error.WriteLine($"{args[0]}({diagnostic.Span.Line},{diagnostic.Span.Column}): {diagnostic.Code} {diagnostic.Message}");
                error.WriteLine($"aos: cannot calibrate: {compile.Error}");
                return 1;
            }

            var criteria = deployment.Contracts.SelectMany(contract => contract.Criteria)
                .Where(criterion => criterion.Evaluator == evaluator && criterion.Evaluation is ModelEvaluation)
                .DistinctBy(CalibrationRecord.Fingerprint).ToArray();
            if (criteria.Length != 1)
                throw new ArgumentException($"'{evaluator}' must be a model evaluator used by one decision rule in this application");

            var criterion = criteria[0];
            var bytes = await File.ReadAllBytesAsync(gold, cancellation).ConfigureAwait(false);
            var cases = JsonSerializer.Deserialize<GoldCase[]>(bytes, GoldJson) ?? throw new JsonException("expected a gold-set array");
            if (cases.Length == 0 || CalibrationRecord.LowerBound(cases.Length, cases.Length) < StandardLoop.MinimumAgreement)
            {
                error.WriteLine($"aos: gold set is too small: {cases.Length} cases cannot reach a 95% lower bound of 0.8 even with perfect agreement");
                return 1;
            }

            var arguments = criterion.Arguments.Where(name => name != "subject").ToArray();
            var examples = new HashSet<string>(StringComparer.Ordinal);
            foreach (var example in cases)
            {
                if (example is null || string.IsNullOrWhiteSpace(example.Subject) || example.Inputs is null
                    || !example.Inputs.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(arguments)
                    || example.Inputs.Values.Any(value => value is null))
                    throw new JsonException("each gold case needs a subject, inputs matching the criterion's arguments, and an expectedPass label");

                if (!examples.Add(StandardLoop.JudgeInput(example.Subject, Inputs(example, arguments))))
                    throw new JsonException("the gold set repeats the same subject and inputs");
            }

            var hash = CalibrationRecord.Hash(bytes);
            var recorded = options.TryGetValue("--recording", out var recording);
            using var http = recorded ? null : OpenAiCompatibleInferenceGateway.CreateHttpClient();
            IInferenceGateway? gateway = null;
            JsonElement[]? answers = null;
            if (recorded)
            {
                answers = JsonSerializer.Deserialize<JsonElement[]>(await File.ReadAllTextAsync(recording!, cancellation).ConfigureAwait(false));
                if (answers?.Length != cases.Length)
                    throw new JsonException("the recording needs one judge answer per gold case, in order");
            }
            else
            {
                var connections = ProviderConnections.Parse(
                    await File.ReadAllTextAsync(options["--providers"], cancellation).ConfigureAwait(false), Environment.GetEnvironmentVariable);
                if (!connections.ContainsKey(offering))
                    throw new ArgumentException($"the providers file has no connection for offering '{offering}'");
                gateway = RoutedInferenceGateway.ForConnections(connections, http!);
            }

            var agreements = 0;
            var instruction = StandardLoop.JudgeInstruction(((ModelEvaluation)criterion.Evaluation!).Rubric);
            var run = Guid.NewGuid().ToString("N");
            for (var i = 0; i < cases.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var example = cases[i];
                var response = answers is not null ? answers[i].GetRawText()
                    : (await gateway!.CompleteAsync(new InferenceRequest(offering, $"calibrate-{evaluator}-{i + 1}", instruction,
                        StandardLoop.JudgeInput(example.Subject, Inputs(example, arguments)), $"calibrate:{run}:{i}"), cancellation).ConfigureAwait(false)).Content;
                var (score, _, _, usable) = StandardLoop.ParseJudgement(response);
                if (usable && criterion.Meets(score!.Value) == example.ExpectedPass)
                    agreements++;
            }

            var record = CalibrationRecord.Create(criterion, offering, hash, DateTimeOffset.UtcNow, cases.Length, agreements, recorded);
            await WriteRecordAsync(fullDestination, record, cancellation).ConfigureAwait(false);
            output.WriteLine($"aos: {evaluator} agreed on {agreements}/{cases.Length}; 95% lower bound {record.AgreementLowerBound.ToString(CultureInfo.InvariantCulture)}");
            if (record.AgreementLowerBound < StandardLoop.MinimumAgreement)
                output.WriteLine("aos: this record does not qualify a mandatory criterion (minimum 0.8)");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or ProviderConfigurationException or InferenceException)
        {
            error.WriteLine($"aos: calibrate: {ex.Message}");
            return 1;
        }
    }

    private static IReadOnlyList<(string Name, string Text)> Inputs(GoldCase example, string[] arguments) =>
        arguments.Select(name => (name, example.Inputs[name])).ToArray();

    private static async Task WriteRecordAsync(string path, CalibrationRecord record, CancellationToken cancellation)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, record.ToJson() + "\n", cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
