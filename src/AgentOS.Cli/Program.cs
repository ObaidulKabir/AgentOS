// AgentOS CLI (aos) entry point. Actual logic lives in Cli.cs, kept testable against plain
// TextWriters instead of this process's real Console streams.
return AgentOS.Cli.Cli.Run(args, Console.Out, Console.Error);
