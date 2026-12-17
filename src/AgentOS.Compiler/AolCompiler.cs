namespace AgentOS.Compiler;

/// <summary>The compiler's identity, which every package it builds records (ADR-0045).</summary>
public static class AolCompiler
{
    /// <summary>
    /// The compiler's version, pinned in every package lock. It changes whenever lowering or the canonical form changes what a
    /// build produces, so a lock says which compiler made its CSM.
    /// </summary>
    public const string Version = "0.1.0";

    /// <summary>
    /// The language edition this compiler reads (AOL §3.4). A manifest records it until <c>package.aol</c> is parsed and
    /// declares its own.
    /// </summary>
    public const string Edition = "2027";
}
