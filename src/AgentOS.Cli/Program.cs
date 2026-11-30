// AgentOS CLI (aos) entry point. Actual logic lives in Cli.cs, kept testable against plain
// TextWriters instead of this process's real Console streams.
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
return await AgentOS.Cli.Cli.RunAsync(args, Console.Out, Console.Error, cancellationToken: cancellation.Token);
