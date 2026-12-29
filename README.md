# Agent OS

Agent OS runs applications declared in Agent Objective Language (AOL). It records execution decisions and applies the application's policies and resource limits as work runs. Its public name is Agent4World; the code, packages and commands keep the AgentOS names.

- [Visit the Agent4World website](https://agent4world.com)
- [Get started with AOL](docs/language/aol-guide.md)
- [Read the architecture and delivery plan](docs/README.md)
- [Ask a how-to question](https://github.com/ObaidulKabir/AgentOS/discussions)
- [Report a bug or suggest a feature](https://github.com/ObaidulKabir/AgentOS/issues/new/choose)
- [Report a security vulnerability privately](SECURITY.md)
- [Contribute a change](CONTRIBUTING.md): outside contributors sign the contributor licence agreement once

## Build from source

You need the .NET SDK named in `global.json`. Build and test everything except the DevWeave adapter:

```text
dotnet build AgentOS.Core.slnf
dotnet test AgentOS.Core.slnf
```

The PostgreSQL tests use the database in `AGENTOS_POSTGRES`; `infra/docker-compose.spike.yml` starts a disposable one on port 55432, which the tests use by default.

`AgentOS.slnx` also builds `src/AgentOS.DevWeave`, which needs the DevWeave repository checked out beside this one.
