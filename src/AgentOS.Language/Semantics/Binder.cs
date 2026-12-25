using AgentOS.Language.Ast;
using AgentOS.Language.Diagnostics;

namespace AgentOS.Language.Semantics;

/// <summary>
/// Builds the symbol table for one module and resolves <see cref="TypeRef"/>s against it.
/// Single-module only: imported names are trusted by name (a capability or agent declared in
/// another module cannot be checked here yet) — see the warnings <see cref="Checker"/> emits
/// instead of hard errors for cross-module references.
/// </summary>
public sealed class Binder
{
    private readonly DiagnosticBag _diagnostics;
    public ModuleFile Module { get; }
    public Dictionary<string, Declaration> Declarations { get; } = [];
    public IReadOnlySet<string> ImportedLeafNames { get; }

    public Binder(ModuleFile module, DiagnosticBag diagnostics)
    {
        Module = module;
        _diagnostics = diagnostics;

        var importedLeaves = new HashSet<string>();
        foreach (var import in module.Imports)
        {
            importedLeaves.Add(import.Alias ?? import.QualifiedName.Split('.')[^1]);
        }
        ImportedLeafNames = importedLeaves;

        foreach (var decl in module.Declarations)
        {
            string? name = decl switch
            {
                TypeDecl t => t.Name,
                ArtifactDecl a => a.Name,
                EnumDecl e => e.Name,
                UnionDecl u => u.Name,
                CapabilityDecl c => c.Name,
                ContractDecl c => c.Name,
                EvaluatorDecl e => e.Name,
                TraitDecl t => t.Name,
                AgentDecl a => a.Name,
                WorkspaceDecl w => w.Name,
                CommandDecl c => c.Name,
                ApplicationDecl a => a.Name,
                _ => null,
            };
            if (name is null) continue;

            if (!Declarations.TryAdd(name, decl))
            {
                _diagnostics.ReportError("AOL3002", $"'{name}' is already declared in this module", decl.Span);
            }
        }
    }

    public TypeSymbol Resolve(TypeRef typeRef)
    {
        if (BuiltInTypes.Generics.Contains(typeRef.Name))
        {
            int expectedArgs = typeRef.Name == "Map" ? 2 : 1;
            if (typeRef.TypeArguments.Count != expectedArgs)
            {
                _diagnostics.ReportError("AOL3001",
                    $"'{typeRef.Name}' takes {expectedArgs} type argument(s), found {typeRef.TypeArguments.Count}", typeRef.Span);
            }
            return new GenericType(typeRef.Name, typeRef.TypeArguments.Select(Resolve).ToList());
        }

        if (BuiltInTypes.Scalars.Contains(typeRef.Name))
            return new BuiltInType(typeRef.Name);

        if (Declarations.TryGetValue(typeRef.Name, out var decl) && decl is TypeDecl or ArtifactDecl or EnumDecl or UnionDecl)
            return new DeclaredType(typeRef.Name, decl);

        _diagnostics.ReportError("AOL3001", $"Unresolved type '{typeRef.Name}'", typeRef.Span);
        return new UnresolvedType(typeRef.Name);
    }

    public CapabilityDecl? FindCapability(string name) =>
        Declarations.GetValueOrDefault(name) as CapabilityDecl;

    public ContractDecl? FindContract(string name) =>
        Declarations.GetValueOrDefault(name) as ContractDecl;

    public TraitDecl? FindTrait(string name) =>
        Declarations.GetValueOrDefault(name) as TraitDecl;

    public EvaluatorDecl? FindEvaluator(string name) =>
        Declarations.GetValueOrDefault(name) as EvaluatorDecl;

    public AgentDecl? FindAgent(string name) =>
        Declarations.GetValueOrDefault(name) as AgentDecl;

    public WorkspaceDecl? FindWorkspace(string name) =>
        Declarations.GetValueOrDefault(name) as WorkspaceDecl;

    public CommandDecl? FindCommand(string name) =>
        Declarations.GetValueOrDefault(name) as CommandDecl;

    /// <summary>True if this name is plausibly resolvable once cross-module resolution exists (locally declared or imported).</summary>
    public bool IsKnownOrImported(string name) => Declarations.ContainsKey(name) || ImportedLeafNames.Contains(name);
}
