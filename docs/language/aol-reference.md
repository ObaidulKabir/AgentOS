# AOL language reference

This is the reference for AOL's syntax: every token, every grammar rule and every keyword the compiler accepts. To learn the language, start with the [guide](aol-guide.md), which teaches it by example. The [language architecture](../architecture/02-aol-language.md) is the larger design, and much of it is not built yet. [Not in the compiler yet](#not-in-the-compiler-yet) lists what is missing.

There are no language editions yet: the package files that would declare one are not implemented. This reference is therefore normative for the compiler in this repository, at the same commit. If the two disagree, one of them has a bug. A test, [`LanguageReferenceTests`](../../tests/AgentOS.Language.Tests/LanguageReferenceTests.cs), checks the parts that can drift:

- the keyword table lists exactly the lexer's keywords;
- each keyword's status matches the parser;
- the appendix names every parsing method in the lexer and parser, and every grammar rule;
- every complete example below compiles;
- the error codes section lists exactly the codes the compiler can report, and each error example reports its code with a message listed for it.

To check a file, run `aos check file.aol`, or from the repository root:

```text
dotnet run --project src/AgentOS.Cli -- check path/to/file.aol
```

`aos check` parses the file, then checks it. The grammar here is what the parser accepts. The checker then reports what the grammar cannot express, such as a name that is not declared or an agent that does not provide the capability its work calls. Each problem is reported with a code, and [Error codes](#error-codes) lists every code with its cause, its fix and an example.

## Notation

The grammar is written in EBNF:

| Form | Meaning |
|---|---|
| `rule = … ;` | Defines `rule`. |
| `"text"` | That exact token. A word in quotes is either a keyword or a contextual word. |
| `a b` | `a`, then `b`. |
| `a \| b` | `a` or `b`. |
| `[ a ]` | `a`, optionally. |
| `{ a }` | `a`, zero or more times. |
| `( a )` | Grouping. |
| `(* … *)` | A comment. |
| `? … ?` | Described in words. |

Rule names written in `PascalCase`, such as `Identifier`, are tokens from the [lexical structure](#lexical-structure). Rule names in `camelCase` are grammar rules.

A quoted word that is not in the [keyword table](#keywords) is a **contextual word**. The lexer reads it as an ordinary `Identifier`, and the parser gives it its meaning only in that one place. Elsewhere it is a normal name. For example, `revise` is a step in a `remediate` block and can name a field anywhere else.

## Lexical structure

A source file is UTF-8 text. The lexer turns it into tokens. Spaces, tabs, carriage returns and line feeds separate tokens and are otherwise ignored.

There is no statement separator. A declaration or member ends where the next one can start, so line breaks rarely matter. They matter in three places:

- A unit word belongs to a number only on the same line: `30 min`.
- `cancel`, `suspend`, `resume` and `reoptimize` take an argument only on the same line.
- An expression continues onto the next line when it can: `a` followed by a line starting `+ b` is `a + b`.

A semicolon is accepted only in a `model` block and a `remediate` block, after an entry.

```ebnf
Identifier         = ( letter | "_" ) { letter | digit | "_" } ;  (* that is not a keyword *)
Keyword            = ? any word in the keyword table ? ;
IntLiteral         = digit { digit } [ magnitude ] ;
magnitude          = "k" | "K" | "m" | "M" | "b" | "B" ;           (* directly after the digits, not followed by a letter or digit *)
DecimalLiteral     = digit { digit } "." digit { digit } ;
StringLiteral      = "'" { character | escape } "'" | '"' { character | escape } '"' ;  (* on one line *)
escape             = ? a backslash, then any character ? ;
TripleQuotedString = '"""' ? any text, over several lines ? '"""' ;
LineComment        = "//" ? the rest of the line ? ;
DocComment         = "///" ? the rest of the line ? ;
BlockComment       = "/*" ? any text, not nested ? "*/" ;
Punctuation        = "{" | "}" | "(" | ")" | "[" | "]" | "," | ":" | ";" | "@" | "." | ".." | "?."
                   | "??" | "?" | "==" | "=" | "!=" | "!" | "+" | "->" | "-" | "*" | "/" | "%"
                   | "<=" | "<" | ">=" | ">" | "&&" | "||" ;
```

**Identifiers.** An identifier starts with a letter or `_` and continues with letters, digits and `_`. A letter is any Unicode letter. Names are case-sensitive, and so are keywords: `Module` is an identifier, while `module` is a keyword. A keyword cannot name a declaration, a field, a parameter or a module segment. `learn.union` is not a valid module name, because `union` is a keyword. In expressions and after a `.`, a keyword can still be used as a name; see [Expressions](#expressions).

**Numbers.** `42` is an integer and `0.95` is a decimal. A decimal needs digits on both sides of the point. An integer may end in a magnitude letter written directly after it: `128k` is 128,000, `2m` is 2,000,000 and `1b` is 1,000,000,000. `m` means million, never minutes: write minutes as `30 min`. A magnitude letter cannot follow a decimal.

**Quantities.** In an expression, a number followed on the same line by a unit word is one quantity: `2 USD`, `30 min`, `128k tokens`, `1.5 hours`. The unit words are `USD`, `EUR`, `GBP`, `tokens`, `min`, `sec`, `hour`, `hours`, `day`, `days` and `ms`, and, for [workspaces and commands](#workspaces-and-commands), `minute`, `minutes`, `second`, `seconds`, `B`, `KB`, `MB`, `GB`, `KiB`, `MiB`, `GiB` and `cores`. A `%` written directly after a number, with no space, makes a percentage: `80%`. With a space, `80 % 7` is the remainder operator.

**Strings.** A string is in single or double quotes and stays on one line. A backslash escapes the next character: `\n`, `\t` and `\r` are a new line, a tab and a carriage return. Any other escaped character stands for itself, as in `\'`, `\"` and `\\`. A triple-quoted string, `"""…"""`, may span lines and has no escapes. Its first and last lines are dropped when blank, and the indentation its lines have in common is removed. That suits instructions:

```text
role """
  You research a market topic.
  Cite every claim.
  """
```

A triple-quoted string can be used wherever an expression can. A `test` description and the implementation name after `implemented by` must be ordinary one-line strings.

**Comments.** `//` starts a comment that runs to the end of the line. `/* … */` is a block comment, which does not nest. `///` starts a documentation comment. The compiler skips it for now, so it is not kept in the compiled specification.

**Other characters.** A character that starts no token is an error. Examples are `#`, `$`, `^`, `~`, a backtick, a backslash outside a string, and `&` or `|` on their own.

## Grammar

### Module

A file is one module. It starts with `module`, then its imports, then declarations in any order.

```ebnf
moduleFile      = "module" qualifiedName { import } { declaration } ;
qualifiedName   = Identifier { "." Identifier } ;
import          = "import" qualifiedName [ "as" Identifier ] ;
declaration     = [ "public" ] ( typeDecl | artifactDecl | enumDecl | unionDecl
                | capabilityDecl | agentDecl | traitDecl | contractDecl
                | evaluatorDecl | applicationDecl | testDecl | workspaceDecl | commandDecl ) ;
```

An import is recorded, but it is not resolved against another file yet. `public` is accepted before every declaration. It is recorded on `type`, `artifact`, `enum`, `union`, `capability`, `agent`, `contract`, `evaluator`, `workspace` and `command`, and has no effect on `trait`, `application` and `test`.

### Types

```ebnf
typeDecl        = "type" Identifier ( "=" typeRef | "{" fieldList "}" ) ;
artifactDecl    = "artifact" Identifier "{" fieldList "}" ;
fieldList       = { Identifier ":" typeRef [ "=" expression ] } ;
enumDecl        = "enum" Identifier "{" { Identifier [ "," ] } "}" ;
unionDecl       = "union" Identifier "{" { unionCase [ "," ] } "}" ;
unionCase       = Identifier [ "(" [ unionCaseField { "," unionCaseField } ] ")" ] ;
unionCaseField  = Identifier ":" typeRef ;
typeRef         = Identifier [ "<" typeRef { "," typeRef } ">" ] [ "?" ] [ "where" expression ] ;
```

- **Fields** are not separated by commas. Each field is a name, a colon, a type and an optional default.
- **Enum members** and **union cases** may be separated by commas.
- **`where`** belongs to the type: it refines the type with a condition, and it comes before a field's default, as in `score: Int where score >= 0 = 1`. In an alias such as `type ShortTitle = Text where size(value) <= 120`, the refined value is called `value`. A rule sees only its own value and the members of enums.
- **`?`** after a type makes it optional.
- **Built-in scalar types:** `Bool`, `Int`, `Decimal`, `Text`, `Id`, `Url`, `Timestamp`, `Date`, `Duration`, `Money`, `Tokens`, `Percentage`, `Score` and `Bytes`.
- **Built-in generic types:** `List`, `Set`, `Map` and `Ref`.

```aol
module ref.data

public type Claim {
  statement: Text
  sources: List<Url> where size(sources) >= 1
  confidence: Score = 1.0
  note: Text?
}

type ShortTitle = Text where size(value) <= 120

artifact Brief {
  title: ShortTitle
  claimsByRegion: Map<Text, List<Claim>>
}

enum Region { EU, UK, US }

union Verdict {
  Approved,
  Rejected(reason: Text),
  NeedsRevision(notes: List<Text>, deadline: Duration)
}
```

### Capabilities

```ebnf
capabilityDecl  = "capability" Identifier "(" parameterList ")" "->" typeRef
                  [ "{" { "effects" effectClass } "}" ] ;
parameterList   = [ parameter { "," parameter } ] ;
parameter       = Identifier ":" typeRef [ "=" expression ] ;
effectClass     = qualifiedName ;  (* none, read.internal, read.external, write.internal or write.external *)
```

`effects` is the only member a capability body takes today.

### Agents and traits

```ebnf
agentDecl       = "agent" Identifier [ "extends" Identifier ]
                  [ "with" Identifier { "," Identifier } ]
                  "{" { agentMember } "}" ;
agentMember     = "role" expression
                | "provides" Identifier { "," Identifier }
                | "uses" Identifier { "," Identifier }
                | "model" modelBlock
                | "autonomy" ruleBlock
                | agentProfile ;
agentProfile    = "profile" Identifier "{" { "model" modelBlock | "autonomy" ruleBlock } "}" ;
traitDecl       = "trait" Identifier "{" { "model" modelBlock | "autonomy" ruleBlock } "}" ;
modelBlock      = "{" { ( "require" | "prefer" ) Identifier [ comparisonTail ] [ ";" ] } "}" ;
comparisonTail  = ( ">" | ">=" | "<" | "<=" | "==" ) additive ;
ruleBlock       = "{" { rule } "}" ;
rule            = ( "allow" | "deny" | "require" "approval" ) ruleWords [ "where" expression ] ;
ruleWords       = { ? any token except "where", "allow", "deny", "require" and "}" ? } ;
```

**Model blocks.** `require` is a hard requirement and `prefer` a soft one. An entry is a name, optionally compared with a value: `require contextWindow >= 128k tokens`.

**Rule blocks.** `autonomy` blocks and `policy` declarations hold rules. A rule is a verdict (`allow`, `deny` or `require approval`), then the words of the action it governs, then an optional `where` condition. The parser keeps the action's words as text, and the checker reads them:

- The first word is the action, such as `call`, `publish`, `spend` or `delegate`. `call X` is the separate action of calling the tool `X`, and `tools` is every tool. Both rules apply to a call of `X`, and the stricter one holds.
- `tools with effects …` reads, but an effect filter is not checked. An `allow` with one allows nothing, and a `deny` or `require approval` with one stops the deployment.
- `ask by role R` lets the agent ask a person holding role `R`. It may end with a deadline, `within 30m`.
- `run C` lets the agent run the declared command `C`. `read W` and `write W` are for the files of the workspace `W`; they are not enforced yet, because agents have no file tools yet. The name must be declared in the module.
- `require approval A` may name who approves, `by role R`, and a deadline, `within 2 h`.
- In a deadline, the units are `ms`, `s`, `m`, `h` and `d`, so in rule words `30m` is 30 minutes. In an expression, `30m` is the number 30,000,000.

Other words, such as `<= 2 USD per assignment`, qualify the action.

```aol
module ref.agents

import std.tools.web.Search as WebSearch

capability GatherFindings(topic: Text, depth: Int = 2) -> Text {
  effects read.external
}

trait Careful {
  model { prefer lowerCost }
  autonomy { deny delegate }
}

agent Researcher with Careful {
  role """
    You research a topic and cite every claim.
    """
  provides GatherFindings
  uses WebSearch

  model {
    require toolUse;
    require contextWindow >= 128k tokens
    prefer lowerCost
  }

  profile fast {
    model { require tier >= standard }
  }

  autonomy {
    allow call
    allow spend <= 2 USD per assignment
    deny publish where size(output.citations) == 0
    require approval publish
  }
}

agent Reviewer extends Researcher {
  role "You check the researcher's claims."
  provides GatherFindings
}
```

### Evaluators and contracts

```ebnf
evaluatorDecl   = "evaluator" Identifier "(" parameterList ")" "->" typeRef evaluatorBody ;
evaluatorBody   = "implemented" "by" Identifier StringLiteral [ "effects" effectClass ]
                | "judged" "by" "model" "{" { "rubric" "=" expression | "model" modelBlock } "}" ;
contractDecl    = "contract" Identifier [ "(" parameterList ")" ] "for" typeRef
                  "{" { criterion | remediateBlock } "}" ;
criterion       = ( "require" | "advise" ) expression
                  [ "independent" ( "by" Identifier | Identifier ) ] ;
remediateBlock  = "remediate" "{" { remediationStep | ";" } "}" ;
remediationStep = ( "revise" | "retry" | "reassign" | "fail"
                  | "escalate" "model"
                  | "request" "waiver" "from" Identifier
                  | "request" "human" [ "review" ] )
                  [ "max" IntLiteral ] ;
```

**Evaluators.** An evaluator either runs in a host extension (`implemented by dotnet "Type.Name"`) or asks a model (`judged by model`).

**Contracts.** A contract gates one type. Inside it, `subject` is the value being judged. A criterion can also name one field of it, or of a parameter, as in `subject.sections`.

- `require` criteria must pass, while `advise` criteria are only recorded.
- `independent by modelFamily`, `by provider` or `by human` says who may not judge the producer's work. `independent L2` names a level instead.
- `remediate` lists, in order, what may happen after a failure.

```aol
module ref.gates

type Findings { claims: List<Text> }

artifact Brief {
  title: Text
  sections: List<Text>
}

evaluator CitationCoverage(subject: Brief, findings: Findings) -> Score
  implemented by dotnet "Acme.Quality.CitationCoverage"
  effects none

evaluator Consistency(subject: Brief, findings: Findings) -> Score
  judged by model {
    rubric = """
      Score from 0 to 1 how well the findings support every factual sentence.
      """
    model { require tier >= advanced }
  }

contract BriefAcceptance(findings: Findings) for Brief {
  require CitationCoverage(subject, findings) == 1.0
  require Consistency(subject, findings) >= 0.8
    independent by modelFamily
  advise size(subject.sections) >= 2

  remediate {
    revise max 2; retry max 1
    escalate model max 1
    reassign
    request waiver from editor
    request human review
    fail
  }
}

capability ComposeBrief(findings: Findings) -> Brief { effects none }

agent Writer {
  role "You write a concise brief."
  provides ComposeBrief
}

application Briefing {
  requires role editor
  input findings: Findings

  objective Produce achievement {
    work compose = ComposeBrief(findings) by Writer
      accept BriefAcceptance(findings)
    outcome brief = compose.output
  }
}
```

### Applications

```ebnf
applicationDecl   = "application" Identifier "{" { applicationMember } "}" ;
applicationMember = requiresDecl | inputDecl | outputDecl | configDecl | budgetDecl
                  | spaceDecl | objectiveDecl | policyDecl | reaction | attemptsLimit ;
attemptsLimit   = "attempts" "max" [ "-" ] IntLiteral ;
requiresDecl    = "requires" ( "role" Identifier | "source" Identifier ":" typeRef ) ;
inputDecl       = "input" Identifier ":" typeRef [ "=" expression ] ;
outputDecl      = "output" Identifier ":" typeRef [ "=" expression ] ;
configDecl      = "config" Identifier ":" typeRef [ "=" expression ] ;
budgetDecl      = "budget" "{" { budgetLimit | "warn" "at" expression } "}" ;
budgetLimit     = Identifier ( "<=" | ">=" ) expression ;
spaceDecl       = "space" Identifier Identifier "{" { "members" Identifier { "," Identifier } } "}" ;
objectiveDecl   = "objective" Identifier objectiveKind "{" { workDecl | outcomeDecl } "}" ;
objectiveKind   = "achievement" | "maintenance" | "optimization" | "reactive" ;
outcomeDecl     = "outcome" Identifier "=" expression [ "accept" expression ] ;
workDecl        = "work" Identifier "=" Identifier "(" argumentList ")" "by" Identifier { workClause } ;
workClause      = "after" Identifier [ "soft" ] | "accept" expression ;
policyDecl      = "policy" Identifier "{" { rule | attemptsLimit } "}" ;
reaction        = "on" eventPattern [ "where" expression ] "{" { command } "}" ;
eventPattern    = Identifier { "." ( Identifier | "*" ) } ;
command         = "switch" Identifier "to" "profile" Identifier
                | "notify" Identifier
                | "activate" Identifier
                | "assign" Identifier "to" Identifier
                | ( "cancel" | "suspend" | "resume" | "reoptimize" ) [ Identifier ]  (* the argument only on the same line *)
                | "request" "revision" "of" Identifier ;
```

**Attempt limit.** `attempts max N` in an application, or in a policy, is how many times one model call may be tried. `N` is the total number of tries and must be a whole number from 1 to 2,147,483,647. A policy may lower the application's limit and never raise it. A contract's `retry max` is a different clause: it counts extra tries after the first.

**Inputs, outputs and config.** `input`, `output` and `config` each declare a name, a type and an optional value.

**Spaces.** A space's second name is its collaboration pattern, such as `directed`.

**Work.** `work name = Capability(arguments) by Agent` calls a capability and assigns the call to an agent. An argument can name a work item's whole result, `gather.output`, or one field of it, `read.output.supplier.name`. It cannot calculate with a result. When the capability returns anything but `Text`, a run publishes only an answer that fits that type.

- Naming an earlier item's result, as in `gather.output`, makes the item depend on it.
- `after gather` adds the dependency explicitly. `after gather soft` is accepted and stored as an ordinary `after`.
- `accept` names the contract that gates the item's output.

**Outcomes.** An objective can declare one `outcome`. Its expression must be a direct `<work>.output` reference to a work item in that objective. An optional `accept Contract(args)` uses the same calling convention as a work gate. The contract's subject type must match the capability's return type. After the last work item, the quality engine judges the outcome by this contract, and the execution completes only when it passes. Every `require` criterion runs, even after one fails. Deployment warns when a contract omits the original application input, when one of its `require` criteria cannot be decided, and when it has none.

Contract arguments may refer to a work item's `.output` in the same objective or to the application's sole input without a default. Work gates already have their own draft as `subject`, so they can only take other work items' outputs as arguments. Those references also add dependencies. A work gate that takes the application input receives the original stored input.

The execution then shows how its outcome stands: `Accepted`, `Rejected`, `Inconclusive` or `NotEvaluated`. The guide explains the values and [how to read them](aol-guide.md#reading-the-outcome).

**Reactions.** A reaction's event pattern starts with an event family the runtime knows: `Application`, `Deployment`, `Execution`, `Objective`, `WorkItem`, `WorkAssigned`, `Agent`, `AgentInstance`, `Space`, `Member`, `Interaction`, `Delegation`, `Artifact`, `Memory`, `Context`, `Budget`, `Allocation`, `QualityGate`, `Evaluation`, `Approval`, `Permission`, `CommandRejected`, `Resource`, `Timer`, `Remediation` or `Audit`. `Budget.*` matches every event in the family. In the `where` guard, `event` is the event that occurred.

```aol
module ref.apps

capability GatherFindings(topic: Text) -> Text { effects read.external }
capability ComposeBrief(findings: Text) -> Text { effects none }

agent Researcher {
  role "You research the topic."
  provides GatherFindings
}

agent Writer {
  role "You write the brief."
  provides ComposeBrief
  profile fast { model { require tier >= standard } }
}

application MarketBrief {
  requires role editor
  requires source notes: Text

  input topic: Text
  input deadline: Duration = 30 min
  config currency: Text = "USD"
  output brief: Text = topic

  budget {
    money <= 10 USD
    modelCalls <= 4
    wallTime <= deadline
    warn at 80%
  }

  space Team directed {
    members Researcher, Writer
  }

  policy Spend {
    deny spend where amount > 10 USD
  }

  objective ProduceBrief achievement {
    work gather = GatherFindings(topic) by Researcher
    work compose = ComposeBrief(gather.output) by Writer
      after gather soft
    outcome brief = compose.output
  }

  on Budget.ThresholdReached where event.scope == execution {
    switch Writer to profile fast
    notify editor
  }

  on Objective.* {
    activate ProduceBrief
    assign compose to Writer
    request revision of compose
    suspend
    resume
    reoptimize
  }

  on Budget.Exhausted {
    cancel
  }
}
```

### Tests

```ebnf
testDecl        = "test" StringLiteral "{" { givenStmt | "expect" expression } "}" ;
givenStmt       = "given" Identifier [ ":" typeRef ] "=" expression ;
```

A test checks the specification without running an agent: `given` binds a name, and `expect` asserts an expression. `aos test` runs every test. In a test, `fixture("path.json")` loads a JSON file, as the guide describes.

### Workspaces and commands

```ebnf
workspaceDecl   = "workspace" Identifier "{" { workspaceMember | ";" } "}" ;
workspaceMember = "source" ( "git" StringLiteral [ "at" "commit" StringLiteral ] | "folder" StringLiteral )
                | "image" StringLiteral
                | workspaceLimits ;
workspaceLimits = "limits" "{" { ( "memory" | "disk" | "files" ) expression | "," | ";" } "}" ;
commandDecl     = "command" Identifier "in" Identifier "{" { commandMember | ";" } "}" ;
commandMember   = "run" expression
                | "parameter" Identifier ":" typeRef "matching" StringLiteral
                | "hosts" expression
                | "timeout" expression
                | commandLimits ;
commandLimits   = "limits" "{" { ( "cpu" | "memory" | "output" | "timeout" ) expression | "," | ";" } "}" ;
```

A command is a program an agent may ask to run, and a workspace is the copy of the files it runs on ([ADR-0058](../architecture/decisions/0058-isolated-commands-and-workspace-files.md)). `aos run --local --sandbox <file>` runs them in containers ([how to](aol-guide.md#let-agents-run-commands)). Without `--sandbox`, and on a server, no command is offered to an agent and none runs. The words above are not reserved, so they can still be used as names.

**Workspaces.** The source is a git repository at a pinned commit, or a folder that is copied. An image is pinned by its digest. The largest limits are 32 GB of memory, 50 GB of disk and 200,000 files. Without limits, a workspace gets 2 GB, 5 GB and 100,000 files. A workspace without an image cannot run commands.

**Commands.** `run` is a list: the program, then its arguments. Text in quotes is fixed, and a bare name is a parameter, whose value the agent fills in. Each parameter has a type (`Text`, `Int`, `Decimal` or `Bool`) and a pattern, which is a .NET regular expression. The pattern must match the whole value, even without `^` and `$`. `hosts` lists the exact host names the command may reach; it has no effect yet, because every command runs without a network. The largest limits are 1 hour, 16 cores, 32 GB of memory and 10 MB of output. Without limits, a command gets 10 minutes, 2 cores, its workspace's memory and 16,000 characters of output. It never gets more memory than its workspace, and the journal keeps at most 65,024 characters of its output: the start and the end.

An agent may run a command only when one of its rules allows it. It does so with the built-in tool `run_command`, and it reads the exit code and the output as untrusted data.

```aol
module ref.commands

workspace Repo {
  source git "https://github.com/acme/shop" at commit "0123456789abcdef0123456789abcdef01234567"
  image "mcr.microsoft.com/dotnet/sdk@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
  limits { memory 4 GB, disk 10 GB, files 50000 }
}

command Test in Repo {
  run ["dotnet", "test", "--no-restore", "--filter", filter]
  parameter filter: Text matching "[A-Za-z0-9_.]{1,100}"
  timeout 10 minutes
  limits { cpu 2, memory 4 GB, output 64 KB }
}

agent Coder {
  role "You fix failing tests."
  autonomy { allow run Test }
}
```

### Expressions

Expressions follow [CEL](https://cel.dev). They appear in refinements, defaults, rule conditions, contract criteria, reaction guards and tests.

```ebnf
expression      = ternary ;
ternary         = coalesce [ "?" expression ":" expression ] ;
coalesce        = orExpr { "??" orExpr } ;
orExpr          = andExpr { ( "||" | "or" ) andExpr } ;
andExpr         = equality { ( "&&" | "and" ) equality } ;
equality        = relational { ( "==" | "!=" ) relational } ;
relational      = additive { ( "<" | "<=" | ">" | ">=" ) additive | "in" rangeOperand } ;
rangeOperand    = additive [ ".." additive ] ;
additive        = multiplicative { ( "+" | "-" ) multiplicative } ;
multiplicative  = unary { ( "*" | "/" | "%" ) unary } ;
unary           = ( "!" | "not" | "-" ) unary | postfix ;
postfix         = callOrPrimary { postfixOp } ;
callOrPrimary   = name "(" argumentList ")" | primary ;
postfixOp       = ( "." | "?." ) memberName [ "(" argumentList ")" ] | "[" expression "]" ;
memberName      = Identifier | Keyword ;
argumentList    = [ expression { "," expression } ] ;
primary         = "(" expression ")" | matchExpr | listLiteral | mapLiteral
                | number [ unit ] | StringLiteral | TripleQuotedString
                | "true" | "false" | "null" | name ;
name            = Identifier | Keyword ;  (* a keyword other than true, false, null, match and not *)
number          = IntLiteral | DecimalLiteral ;
unit            = "%" | unitWord ;  (* "%" directly after the number; a unit word on the same line *)
unitWord        = "USD" | "EUR" | "GBP" | "tokens" | "min" | "sec" | "hour" | "hours" | "day" | "days" | "ms"
                | "minute" | "minutes" | "second" | "seconds" | "B" | "KB" | "MB" | "GB" | "KiB" | "MiB" | "GiB" | "cores" ;
listLiteral     = "[" [ expression { "," expression } ] "]" ;
mapLiteral      = "{" [ mapEntry { "," mapEntry } ] "}" ;
mapEntry        = expression ":" expression ;
matchExpr       = "match" expression "{" [ matchArm { "," matchArm } ] "}" ;
matchArm        = Identifier [ "(" [ Identifier { "," Identifier } ] ")" ] "->" expression ;
```

Operators, from tightest to loosest:

| Level | Operators | Grouping |
|---|---|---|
| Postfix | `.` `?.` `[ ]` call | left to right |
| Unary | `!` `not` `-` | right to left |
| Multiplicative | `*` `/` `%` | left to right |
| Additive | `+` `-` | left to right |
| Relational | `<` `<=` `>` `>=` `in` | left to right |
| Equality | `==` `!=` | left to right |
| And | `&&` `and` | left to right |
| Or | `\|\|` `or` | left to right |
| Coalesce | `??` | left to right |
| Conditional | `condition ? whenTrue : whenFalse` | right to left |

Equality binds more loosely than `<` and `in`, so `a < b == c < d` compares two results.

**Names and members.** A name is an identifier, or a keyword used as a name: `output.citations` reads the `output` value, and `.output` and `.role` are valid member names. `?.` reads a member that may be missing.

**Calls.** A call is `f(x)` on a plain name, or `x.f(y)` on a member. The functions are `size`, `contains`, `startsWith`, `endsWith`, `sum`, `min`, `max` and `distinct`, and each can be called either way. The list macros are `all`, `exists`, `exists_one`, `filter` and `map`. A macro takes a loop variable and a body: `claims.all(c, size(c) >= 1)`.

**Literals.** `in` tests a range, `a..b`, which includes both ends, or membership in a list. A list is `[1, 2]`. A map is `{ 'key': value }`, and its key is an expression, so quote a key that is fixed text. In a `match`, every case of the union must have an arm. An arm can bind the case's fields.

**Names the checker provides.** Some names have a value only in one place: `value` in an alias's refinement, `subject` in a contract, and `event` in a reaction guard.

```aol
module ref.expressions

union Verdict {
  Approved,
  Rejected(reason: Text)
}

test "operators, literals and match" {
  given claims: List<Text> = ['cited', 'cited', 'open']
  given title = "Market brief"
  given item = { 'name': 'brief', 'count': 2 }
  given verdict = { 'case': 'Rejected', 'reason': 'too speculative' }
  expect size(claims) in 1..10
  expect 3 in [1, 2, 3]
  expect claims.all(c, size(c) >= 1) and not claims.exists(c, c == '')
  expect claims.exists_one(c, c == 'open') or false
  expect claims.filter(c, c == 'cited').size() == 2
  expect claims.map(c, size(c)).sum() == 14
  expect title.startsWith('Market') && !title.endsWith('x') || true
  expect (size(title) > 0 ? 'yes' : 'no') == 'yes'
  expect (item?.missing ?? null) == null
  expect item.count * 2 - 1 == 3 && 7 % 2 == 1 && 6 / 2 == 3
  expect 2 USD + 3 USD == 5 USD
  expect claims[0] == 'cited'
  expect match verdict {
    Approved -> false,
    Rejected(reason) -> reason == 'too speculative'
  }
}
```

## Keywords

The lexer reserves these words.

- **Used** words have the meaning given in the grammar.
- **Reserved** words are kept for the larger design, and no grammar rule uses them yet. A reserved word still cannot name a declaration. It can appear among a rule's words, such as `per` in `allow spend <= 2 USD per assignment`, and as a member name after `.`.
- Contextual words, such as `achievement`, `none`, `revise` and the unit words, are not in this table, because the lexer reads them as identifiers. [Notation](#notation) explains them.

The examples for reserved words show the design's intended form, which the compiler does not accept yet.

| Keyword | Status | Meaning | Rule | Example |
|---|---|---|---|---|
| `accept` | Used | The contract that gates a work item's output. | `workClause` | `accept BriefAcceptance(findings)` |
| `activate` | Used | Command: activate an objective. | `command` | `activate ProduceBrief` |
| `advise` | Used | A contract criterion that is recorded and does not fail the gate. | `criterion` | `advise Readability(subject) >= 0.6` |
| `after` | Used | A work item waits for another one. | `workClause` | `after gather` |
| `agent` | Used | Declares an agent. | `agentDecl` | `agent Writer { role "You write." }` |
| `allow` | Used | Rule verdict: the action is allowed. | `rule` | `allow call` |
| `and` | Used | Logical and, the same as `&&`. | `andExpr` | `a and b` |
| `application` | Used | Declares the application a run starts. | `applicationDecl` | `application Briefing { input topic: Text }` |
| `approval` | Used | In `require approval`: the action needs a person's approval. | `rule` | `require approval publish` |
| `artifact` | Used | Declares a record the application publishes. | `artifactDecl` | `artifact Brief { title: Text }` |
| `as` | Used | Gives an import another name. | `import` | `import std.tools.web.Search as WebSearch` |
| `assign` | Used | Command: assign a work item to an agent. | `command` | `assign compose to Writer` |
| `at` | Used | In a budget, `warn at` sets the warning threshold. | `budgetDecl` | `warn at 80%` |
| `audit` | Reserved | A contract clause that sends a sample of accepted work to a person. Not in the compiler yet. | — | `audit 5% by editor` |
| `autonomy` | Used | The rules that govern what an agent may do. | `agentMember` | `autonomy { allow call }` |
| `best` | Reserved | Competing work: run several attempts and keep the best. Not in the compiler yet. | — | `competing 3 select best by BriefAcceptance(findings)` |
| `budget` | Used | The application's spending and time limits. | `budgetDecl` | `budget { money <= 10 USD }` |
| `by` | Used | Who: a work item's agent, an evaluator's host, a model judge, or an independent judge. | `workDecl` | `work compose = ComposeBrief(findings) by Writer` |
| `calibrated` | Reserved | A contract clause that requires the evaluator to be calibrated. Not in the compiler yet. | — | `calibrated failureRecall >= 0.95 over 200 samples` |
| `cancel` | Used | Command: cancel. | `command` | `cancel` |
| `capability` | Used | Declares a typed operation. | `capabilityDecl` | `capability Summarize(text: Text) -> Text` |
| `config` | Used | An application configuration value. | `configDecl` | `config currency: Text = "USD"` |
| `context` | Reserved | Agent and application `context` sections. Not in the compiler yet. | — | `context { … }` |
| `contract` | Used | Declares a quality gate for one type. | `contractDecl` | `contract BriefAcceptance for Brief { require size(subject.title) > 0 }` |
| `cost` | Reserved | A capability's cost estimate. Not in the compiler yet. | — | `cost estimate per 1k tokens` |
| `deny` | Used | Rule verdict: the action is refused. A `deny` wins over an `allow`. | `rule` | `deny publish` |
| `depends` | Reserved | A package's dependency, in its manifest. Not in the compiler yet. | — | `depends std ^1.0` |
| `edition` | Reserved | A package's language edition, in its manifest. Not in the compiler yet. | — | `edition 2027` |
| `effects` | Used | What a capability or evaluator touches. | `capabilityDecl` | `effects read.external` |
| `emit` | Reserved | Command: publish an application event. Not in the compiler yet. | — | `emit BriefReady(brief)` |
| `enum` | Used | Declares a closed set of names. | `enumDecl` | `enum Region { EU, UK, US }` |
| `estimate` | Reserved | A capability's cost estimate. Not in the compiler yet. | — | `cost estimate per 1k tokens` |
| `evaluator` | Used | Declares a check, run by a host extension or judged by a model. | `evaluatorDecl` | `evaluator Readability(subject: Brief) -> Score implemented by dotnet "Acme.Readability"` |
| `expect` | Used | A test's assertion. | `testDecl` | `expect size(claims) == 3` |
| `extends` | Used | Names an agent's base agent. | `agentDecl` | `agent Senior extends Researcher { role "You review." }` |
| `extensions` | Reserved | A package's host extension projects, in its manifest. Not in the compiler yet. | — | `extensions dotnet "src/Acme.Extensions.csproj"` |
| `fallback` | Reserved | A contract clause naming who judges when the evaluator cannot. Not in the compiler yet. | — | `fallback human editor` |
| `false` | Used | The boolean false. | `primary` | `expect claims.exists(c, c == '') == false` |
| `for` | Used | The type a contract gates. | `contractDecl` | `contract BriefAcceptance for Brief { … }` |
| `from` | Used | In `request waiver from`: the role that may grant a waiver. | `remediationStep` | `request waiver from editor` |
| `given` | Used | Binds a name in a test. | `givenStmt` | `given claims = ['cited']` |
| `implemented` | Used | An evaluator run by a host extension. | `evaluatorBody` | `implemented by dotnet "Acme.Quality.CitationCoverage"` |
| `import` | Used | Brings a name from another module into scope. | `import` | `import std.tools.web.Search` |
| `in` | Used | Tests a range or membership in a list. | `relational` | `size(claims) in 3..50` |
| `inconclusive` | Reserved | A contract clause for results below a confidence. Not in the compiler yet. | — | `inconclusive below confidence 0.7` |
| `independent` | Used | Who may not judge the producer's work. | `criterion` | `independent by modelFamily` |
| `input` | Used | A value the application receives when a run starts. | `inputDecl` | `input topic: Text` |
| `judged` | Used | An evaluator judged by a model. | `evaluatorBody` | `judged by model { rubric = "Score 0 to 1." }` |
| `let` | Reserved | A named constant. Not in the compiler yet. | — | `let greeting: Text = "Hello"` |
| `match` | Used | Chooses a result by a union value's case. | `matchExpr` | `match verdict { Approved -> 1, Rejected(reason) -> 0 }` |
| `members` | Used | The agents in a space. | `spaceDecl` | `members Researcher, Writer` |
| `model` | Used | Model requirements. Also in `judged by model` and `escalate model`. | `modelBlock` | `model { require toolUse }` |
| `module` | Used | Names the file's module. | `moduleFile` | `module acme.research.brief` |
| `not` | Used | Logical not, the same as `!`. | `unary` | `not done` |
| `notify` | Used | Command: notify a role or person. | `command` | `notify editor` |
| `null` | Used | The missing value. | `primary` | `item?.missing ?? null` |
| `objective` | Used | An outcome the application pursues. | `objectiveDecl` | `objective ProduceBrief achievement { … }` |
| `on` | Used | A reaction to an event. | `reaction` | `on Budget.* { notify editor }` |
| `optimize` | Reserved | An optimization profile section. Not in the compiler yet. | — | `optimize { objective lexicographic }` |
| `or` | Used | Logical or, the same as `\|\|`. | `orExpr` | `a or b` |
| `outcome` | Used | Names the value an objective produces. | `outcomeDecl` | `outcome brief = compose.output` |
| `output` | Used | A value the application returns. | `outputDecl` | `output brief: Text = topic` |
| `package` | Reserved | Names a package, in its manifest. Not in the compiler yet. | — | `package acme.research` |
| `per` | Reserved | No grammar rule yet. It appears among a rule's words. | — | `allow spend <= 2 USD per assignment` |
| `pin` | Reserved | Pins a model block to one offering. Not in the compiler yet. | — | `pin offering-id` |
| `policy` | Used | A named rule block that applies to every command in the application. | `policyDecl` | `policy Spend { deny spend where amount > 10 USD }` |
| `prefer` | Used | A soft model requirement. | `modelBlock` | `prefer lowerCost` |
| `profile` | Used | A named variant of an agent's model and autonomy. Also in `switch … to profile`. | `agentProfile` | `profile fast { model { require tier >= standard } }` |
| `propose` | Reserved | Command: propose new work. Not in the compiler yet. | — | `propose work check = Verify(brief) by Reviewer` |
| `provides` | Used | The capabilities an agent performs. | `agentMember` | `provides Summarize, Restate` |
| `public` | Used | Exports a declaration from its package. | `declaration` | `public type Claim { statement: Text }` |
| `quality` | Reserved | A capability's expected quality. Not in the compiler yet. | — | `quality expected Faithfulness >= 0.9` |
| `reoptimize` | Used | Command: ask for allocations to be planned again. | `command` | `reoptimize` |
| `remediate` | Used | What may happen, in order, after a contract fails. | `remediateBlock` | `remediate { revise max 2; fail }` |
| `require` | Used | A hard model requirement, a contract criterion that must pass, or with `approval` a rule verdict. | `modelBlock` | `require contextWindow >= 128k tokens` |
| `requires` | Used | An application needs a role or a source. | `requiresDecl` | `requires role editor` |
| `resume` | Used | Command: resume. | `command` | `resume` |
| `role` | Used | An agent's instruction. Also in `requires role`. | `agentMember` | `role "You summarize the input."` |
| `rubric` | Used | What a model judge scores. | `evaluatorBody` | `rubric = "Score 0 to 1 how clear it is."` |
| `soft` | Used | In `after x soft`. Accepted and stored as an ordinary `after`. | `workClause` | `after gather soft` |
| `space` | Used | A collaboration space and its members. | `spaceDecl` | `space Team directed { members Researcher, Writer }` |
| `suspend` | Used | Command: suspend. | `command` | `suspend` |
| `switch` | Used | Command: switch an agent to a profile. | `command` | `switch Writer to profile fast` |
| `test` | Used | Declares a specification test. | `testDecl` | `test "sizes" { expect size([1]) == 1 }` |
| `to` | Used | In `switch … to profile` and `assign … to`. | `command` | `assign compose to Writer` |
| `trait` | Used | A reusable model and autonomy block that agents compose. | `traitDecl` | `trait Careful { autonomy { deny delegate } }` |
| `true` | Used | The boolean true. | `primary` | `expect true` |
| `type` | Used | Declares a record type or an alias. | `typeDecl` | `type ShortTitle = Text where size(value) <= 120` |
| `union` | Used | Declares a value that is one of several cases. | `unionDecl` | `union Verdict { Approved, Rejected(reason: Text) }` |
| `uses` | Used | Capabilities or tools an agent may call. | `agentMember` | `uses Search` |
| `version` | Reserved | A package's version, in its manifest. Not in the compiler yet. | — | `version 0.1.0` |
| `warn` | Used | A budget's warning threshold. | `budgetDecl` | `warn at 80%` |
| `when` | Reserved | The condition a maintenance objective keeps true. Not in the compiler yet. | — | `holds when FaqConsistency(faq, docs) >= 0.95` |
| `where` | Used | A condition: a type's refinement, a rule's condition or a reaction's guard. | `typeRef` | `List<Url> where size(sources) >= 1` |
| `with` | Used | The traits an agent composes. | `agentDecl` | `agent Researcher with Careful { role "You research." }` |
| `work` | Used | A work item: one capability call, assigned to an agent. | `workDecl` | `work gather = GatherFindings(topic) by Researcher` |

## Not in the compiler yet

The [language architecture](../architecture/02-aol-language.md) and [resource and quality architecture](../architecture/05-resource-quality.md) describe more than the compiler accepts. The parser reports an error for each of these, unless the table says it reads the construct and ignores part of it.

| Construct | Designed form | Where it is described |
|---|---|---|
| Package manifest | `package`, `version`, `edition`, `depends`, `extensions` | Architecture §3.1 |
| Resolving an `import` | An import is recorded but not looked up in another file. | Architecture §3.2 |
| Kept documentation comments | `///` comments are skipped instead of kept in the compiled specification. | Architecture §3.3 |
| Named constants | `let name: Type = expression` | Architecture Appendix A |
| Extension declarations | `extensionDecl` | Architecture Appendix A |
| Objectives and policies outside an application | A top-level `objective` or `policy` | Architecture Appendix A |
| A field's refinement after its default | `name: Type = default where condition`; the compiler takes `where` before the default | Architecture Appendix A |
| Capability members other than `effects` | `quality expected …`, `cost estimate per …`, the `irreversible` flag | Architecture §4.4 |
| Agent sections | `context`, `execution`, `behavior`, and `role from "file"` | Architecture §4.2 |
| Pinning a model | `pin` in a model block, and fallback and escalation rules | Architecture §4.2 |
| Evaluator permissions | `permissions [...]` after `implemented by` | Architecture Appendix A |
| Objective members | Nested objectives, `plan`, `trigger`, `deadline`, `holds when`, `check every`, `repair`, and a `budget` inside an objective | Architecture §4.5 |
| Competing work | `competing 3 select best by Contract(args)` | Architecture §4.6 |
| A real soft dependency | `after x soft` is stored as an ordinary `after`. | Architecture §4.6 |
| Contract clauses | `calibrated`, `fallback`, `inconclusive`, `audit` | Resource and quality architecture §15 |
| An application `context` section | `context { … }` | Architecture Appendix A |
| More commands | `propose work …`, `emit Event(…)`, `request approval from … to …`, `with <Template>` on `notify` and `request revision` | Architecture §8.2 |
| Optimization profiles | `optimize { … }` | Resource and quality architecture §15 |
| Regular expressions | The function `matches` | Guide |

## Error codes

`aos check` prints each problem on one line: the file, the line and column, the severity, the code and the message.

```text
brief.aol(4,1): error AOL3002: 'Note' is already declared in this module
```

- **Errors and warnings.** Errors make `aos check` fail. Warnings are printed, but the check still passes. Six codes are warnings: AOL3006, AOL3008, AOL3013, AOL3022, AOL3031 and AOL3043. AOL3043 is about a command that is a shell. Each of the others is about a name the compiler cannot confirm, which may still be right.
- **Stages.** The first digit says which stage found the problem: 1 when reading characters (the lexer), 2 when reading the grammar (the parser), 3 when checking what the declarations mean (the checker). The checker runs even when the parser found errors.
- **Fix the first problem first.** After an error, the parser skips one token at a time until it can go on, so one mistake often brings more messages after it. The examples below say when that happens.
- **Positions.** The line and column are where the compiler noticed the problem. For a problem with a whole declaration, they point at the declaration's last line, column 1. For a comment or string that is never closed, they point at the end of the file, and the column can come out wrong.
- **Placeholders.** In the messages below, a word in braces, such as `{name}`, stands for text from your file.

[`LanguageReferenceTests`](../../tests/AgentOS.Language.Tests/LanguageReferenceTests.cs) checks this section against the compiler. Every code the compiler can report is listed here, and nothing else is. Each example must report its code first, with one of the messages listed for that code. Each message listed must come up in at least one example.

### Reading characters: AOL1000 to AOL1004

#### AOL1000

A character that AOL does not use.

- **Severity:** error, from the lexer.
- **Message:** `Unexpected character '{character}'`
- **Cause:** The file has a character that is not part of any AOL token, such as `#`, `$`, `^`, `~`, a backtick, or a single `&` or `|`. A common case is `#` written to start a comment.
- **Fix:** Remove the character. A comment starts with `//`, or is written `/* … */`. For "and" and "or", write `&&` and `||`, or `and` and `or`.

```aol error AOL1000
module ref.errors

type Note = Text # a short note
```

The parser then reports AOL2003 for each word after the `#`.

#### AOL1001

A block comment that is never closed.

- **Severity:** error, from the lexer.
- **Message:** `Unterminated block comment`
- **Cause:** A `/*` has no `*/` after it, so the rest of the file is part of the comment.
- **Fix:** Close the comment with `*/`. Block comments do not nest: the first `*/` closes the comment.

```aol error AOL1001
module ref.errors

type Note = Text
/* a comment that never ends
```

#### AOL1002

A triple-quoted string that is never closed.

- **Severity:** error, from the lexer.
- **Message:** `Unterminated triple-quoted string`
- **Cause:** A `"""` starts a string that runs to the next `"""`. Without one, the string runs to the end of the file.
- **Fix:** Close the string with `"""`.

```aol error AOL1002
module ref.errors

agent Helper {
  role """
    You help.
}
```

The `}` is inside the string, so the parser then reports AOL2001 for the missing `}`.

#### AOL1003

A string that is not closed on its line.

- **Severity:** error, from the lexer.
- **Message:** `Unterminated string literal`
- **Cause:** A string in `"…"` or `'…'` must end on the line where it starts. A line break, or the end of the file, comes before the closing quote.
- **Fix:** Close the string on the same line. For text over several lines, use a triple-quoted string, `"""…"""`. A test's description and an evaluator's `implemented by` name must be one-line strings.

```aol error AOL1003
module ref.errors

agent Helper {
  role "You help.
}
```

#### AOL1004

A number is too large.

- **Severity:** error, from the lexer.
- **Message:** `The number '{text}' is too large`
- **Cause:** A whole number can be at most 9,223,372,036,854,775,807, counting a magnitude letter such as `b`. A decimal can have about 28 digits before the point.
- **Fix:** Use a smaller number.

```aol error AOL1004
module ref.errors

type Big { size: Int = 99999999999999999999 }
```

### Reading the grammar: AOL2001 to AOL2099

#### AOL2001

A token the grammar needs is missing.

- **Severity:** error, from the parser.
- **Message:** `Expected {expected} {context}, found {found} '{text}'`
- **Message:** `Expected a union case name, found '{text}'`
- **Cause:** The parser needed one kind of token and found another. `{expected}` and `{found}` are kinds of token, such as `CloseBrace` for `}`, `OpenParen` for `(` and `Identifier` for a name, and `{context}` says where. Common causes are commas between fields (fields have no commas), a keyword used as a name, and a missing `}`. Each case of a union must be a name that is not a keyword.
- **Fix:** Write the token the message names. Where a keyword is used as a name, choose another word: [Keywords](#keywords) lists them.

```aol error AOL2001
module ref.errors

type Note {
  text: Text,
  author: Text
}
```

The parser stops reading the type at the comma, so it then reports AOL2003 for each token left.

```aol error AOL2001
module ref.errors

union Direction { input, output }
```

#### AOL2002

The file does not start with `module`.

- **Severity:** error, from the parser.
- **Message:** `Expected 'module' declaration at the start of the file`
- **Cause:** Every file starts with `module` and the module's name. Only comments may come before it.
- **Fix:** Add a first line such as `module acme.briefing`. No part of the name may be a keyword.

```aol error AOL2002
type Note = Text
```

#### AOL2003

A word that does not start a declaration.

- **Severity:** error, from the parser.
- **Message:** `'{word}' does not start a declaration this parser supports yet (trait/union/contract/evaluator/policy/on/test are not implemented)`
- **Cause:** After `module` and its imports, a module holds only declarations: `type`, `artifact`, `enum`, `union`, `capability`, `trait`, `agent`, `evaluator`, `contract`, `application` and `test`, each optionally after `public`. `policy` and `on` blocks belong inside an application. The list in the message's brackets is out of date: traits, unions, contracts, evaluators and tests are supported. The parser skips one token at a time, so it reports this code for every token until the next declaration.
- **Fix:** Move a `policy` or `on` block into an application, and remove anything else that is not a declaration.

```aol error AOL2003
module ref.errors

policy Spend { deny spend }
```

#### AOL2004

A capability body has something other than `effects`.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not a supported capability member yet (only 'effects' is implemented)`
- **Cause:** The braces after a capability's signature hold only `effects`. The design's `quality`, `cost` and `estimate` sections are not in the compiler yet. The code is reported for each token.
- **Fix:** Keep only `effects`. Put a cost limit in the application's `budget`, or in an autonomy rule such as `allow spend <= 2 USD per assignment`.

```aol error AOL2004
module ref.errors

capability Summarize(text: Text) -> Text {
  cost <= 1 USD
}
```

#### AOL2005

An effect class the compiler does not know.

- **Severity:** error, from the parser.
- **Message:** `Unknown effect class '{name}'`
- **Cause:** `effects` takes one of `none`, `read.internal`, `read.external`, `write.internal` and `write.external`.
- **Fix:** Use one of those. Reading from the web is `read.external`.

```aol error AOL2005
module ref.errors

capability Summarize(text: Text) -> Text {
  effects read.web
}
```

#### AOL2006

An agent body has something an agent cannot hold.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not a supported agent member yet (context/behavior are not implemented)`
- **Cause:** An agent holds `role`, `provides`, `uses`, `model`, `autonomy` and `profile`. The code is reported for each token.
- **Fix:** Name the tools an agent calls with `uses`, as in `uses WebSearch`.

```aol error AOL2006
module ref.errors

agent Helper {
  role "You help."
  tools WebSearch
}
```

#### AOL2007

A model block has an entry that is not `require` or `prefer`.

- **Severity:** error, from the parser.
- **Message:** `Expected 'require' or 'prefer' in a model block`
- **Cause:** Each entry in a `model { … }` block starts with `require` or `prefer`. Choosing one model by name (`pin`) is not in the compiler yet. The code is reported for each token.
- **Fix:** Describe what the model needs, such as `require toolUse` or `prefer lowerCost`.

```aol error AOL2007
module ref.errors

agent Helper {
  model { pin "qwen-max" }
}
```

#### AOL2008

A rule does not start with `allow`, `deny` or `require approval`.

- **Severity:** error, from the parser.
- **Message:** `Expected 'allow', 'deny' or 'require approval' in a rule block`
- **Cause:** Each rule in an `autonomy { … }` or `policy … { … }` block starts with `allow`, `deny` or `require approval`. The code is reported for each token until the next rule.
- **Fix:** Start the rule with one of those, as in `deny publish`.

```aol error AOL2008
module ref.errors

agent Helper {
  autonomy { forbid publish }
}
```

#### AOL2009

An application body has something an application cannot hold.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not a supported application member yet (context is not implemented)`
- **Cause:** An application holds `requires`, `input`, `config`, `output`, `budget`, `space`, `policy`, `objective`, `on` and `attempts max`. The code is reported for each token.
- **Fix:** A time limit is a budget dimension: `budget { wallTime <= 30 min }`.

```aol error AOL2009
module ref.errors

application Briefing {
  timeout 30 min
}
```

#### AOL2010

A budget dimension has no `<=` or `>=`.

- **Severity:** error, from the parser.
- **Message:** `Expected '<=' or '>=' after a budget dimension`
- **Cause:** Each line of a `budget { … }` block is a dimension, then `<=` or `>=`, then a limit, or else `warn at` and a share. The parser reports it once for the line, skips the rest of the line and reads the next one.
- **Fix:** Write `<=` or `>=`, as in `money <= 10 USD`.

```aol error AOL2010
module ref.errors

application Briefing {
  budget { money = 10 USD }
}
```

#### AOL2011

A space body has something other than `members`.

- **Severity:** error, from the parser.
- **Message:** `Only 'members' is implemented inside a space body so far`
- **Cause:** A space body holds only `members` and the agents in it, separated by commas. The code is reported for each token.
- **Fix:** List the agents with `members`, as in `members Writer`.

```aol error AOL2011
module ref.errors

agent Writer { role "You write." }

application Briefing {
  space Team directed {
    lead Writer
  }
}
```

#### AOL2012

An objective body has something other than work and an outcome.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not supported inside an objective body yet (plan/trigger/deadline are not implemented)`
- **Cause:** An objective holds `work` items and an `outcome`. Deadlines, plans and triggers are not in the compiler yet. The code is reported for each token.
- **Fix:** Put a time limit in the application's budget, as in `wallTime <= 2 hours`.

```aol error AOL2012
module ref.errors

application Briefing {
  objective Produce achievement {
    deadline 2 hours
  }
}
```

#### AOL2013

An objective kind the compiler does not know.

- **Severity:** error, from the parser.
- **Message:** `Unknown objective kind '{kind}'`
- **Cause:** After an objective's name comes its kind: `achievement`, `maintenance`, `optimization` or `reactive`.
- **Fix:** Use one of those.

```aol error AOL2013
module ref.errors

application Briefing {
  objective Produce urgent {
  }
}
```

#### AOL2014

An expression is missing.

- **Severity:** error, from the parser.
- **Message:** `Expected an expression, found {found} '{text}'`
- **Cause:** The parser needed a value, such as a name, a number, a string, a list or a call, and found punctuation. Often an operand is missing after an operator. The token it found is skipped, so a `}` it skips is then reported as missing (AOL2001).
- **Fix:** Complete the expression.

```aol error AOL2014
module ref.errors

test "an operand is missing" {
  expect 1 +
}
```

#### AOL2015

A name is missing after a dot.

- **Severity:** error, from the parser.
- **Message:** `Expected a member name after '.', found {found} '{text}'`
- **Cause:** A `.` or `?.` must be followed by the name of a member. A keyword is allowed there.
- **Fix:** Write the member's name, or remove the dot.

```aol error AOL2015
module ref.errors

test "a member name is missing" {
  given title = "Brief"
  expect size(title.) > 0
}
```

#### AOL2016

A contract body has something a contract cannot hold.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not a supported contract member yet (calibrated/fallback/inconclusive/audit are not implemented)`
- **Cause:** A contract holds `require` and `advise` criteria and `remediate` blocks. The design's `calibrated`, `fallback`, `inconclusive` and `audit` are not in the compiler yet. The code is reported for each token.
- **Fix:** Remove it. What to do when a criterion fails goes in `remediate`.

```aol error AOL2016
module ref.errors

artifact Brief { title: Text }

contract BriefAcceptance for Brief {
  require size(subject.title) > 0
  inconclusive fail
}
```

#### AOL2017

A remediation step the compiler does not know.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not a remediation step (revise, retry, escalate model, reassign, request waiver/human review, fail)`
- **Message:** `Unknown request kind '{word}'`
- **Cause:** Each step in `remediate { … }` is `revise`, `retry`, `escalate model`, `reassign`, `request waiver from` a role, `request human review` or `fail`. A step can end with `max` and a number. The code is reported for each token.
- **Fix:** Use one of those steps. To tell a person, add a reaction with `notify` to the application.

```aol error AOL2017
module ref.errors

artifact Brief { title: Text }

contract BriefAcceptance for Brief {
  require size(subject.title) > 0
  remediate {
    notify editor
  }
}
```

```aol error AOL2017
module ref.errors

contract Reviewed for Text {
  require size(subject) > 0
  remediate {
    request review
  }
}
```

#### AOL2018

A judged-by-model block has something other than a rubric and a model.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not supported in a judged-by-model block (expected 'rubric' or 'model')`
- **Cause:** A `judged by model { … }` block holds `rubric = …` and, if needed, `model { … }`. The rubric is the instruction to the model that judges. The code is reported for each token.
- **Fix:** Put the whole instruction in the rubric.

```aol error AOL2018
module ref.errors

evaluator Tone(subject: Text) -> Score
  judged by model {
    rubric = "Score from 0 to 1 how polite the text is."
    prompt = "Is the tone polite?"
  }
```

#### AOL2019

An evaluator does not say how it scores.

- **Severity:** error, from the parser.
- **Message:** `An evaluator needs 'implemented by <host> "..."' or 'judged by model { ... }'`
- **Cause:** After its signature, an evaluator is either `implemented by` a host and the name of the code that scores, or `judged by model { … }`.
- **Fix:** Add one of them, as in `implemented by dotnet "Acme.Quality.Length"`.

```aol error AOL2019
module ref.errors

evaluator Length(subject: Text) -> Score
```

#### AOL2020

A profile has something other than a model and autonomy rules.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not supported in a profile (expected 'model' or 'autonomy')`
- **Cause:** A profile changes only an agent's model and autonomy rules, so it holds `model { … }` and `autonomy { … }`. The role stays the agent's. The code is reported for each token.
- **Fix:** Keep the role in the agent, and describe what the profile changes in `model`, as in `model { prefer lowerCost }`.

```aol error AOL2020
module ref.errors

agent Writer {
  profile fast {
    role "Write quickly."
  }
}
```

#### AOL2021

A reaction has a command the compiler does not know.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not a supported command (switch/notify/activate/assign/cancel/suspend/resume/reoptimize/request revision)`
- **Message:** `Expected 'of' in 'request revision of <work item>'`
- **Message:** `Expected 'request revision of <work item>'`
- **Cause:** The body of `on … { … }` holds the commands `switch`, `notify`, `activate`, `assign`, `cancel`, `suspend`, `resume`, `reoptimize` and `request revision of` a work item. The code is reported for each token.
- **Fix:** Use one of those commands. To end the execution, write `cancel`. To pause it, write `suspend`.

```aol error AOL2021
module ref.errors

application Briefing {
  on Budget.Exhausted {
    stop
  }
}
```

```aol error AOL2021
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
  }
  on WorkItem.Failed {
    request revision compose
  }
}
```

```aol error AOL2021
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
  }
  on WorkItem.Failed {
    request changes
  }
}
```

In the last example, the parser reads `changes` as the work item's name, so the checker then reports AOL3024.

#### AOL2022

A test has something other than `given` and `expect`.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not supported in a test body (expected 'given' or 'expect')`
- **Cause:** A test holds `given` statements, which name values, and `expect` statements, which must be true. The code is reported for each token.
- **Fix:** Write the check as an `expect`, as in `expect 1 == 1`.

```aol error AOL2022
module ref.errors

test "assert is not a test statement" {
  assert 1 == 1
}
```

#### AOL2023

A trait has something other than a model and autonomy rules.

- **Severity:** error, from the parser.
- **Message:** `'{word}' is not supported in a trait (expected 'model' or 'autonomy')`
- **Cause:** A trait holds `model { … }` and `autonomy { … }`, which every agent that is declared `with` the trait gets. The role belongs to each agent. The code is reported for each token.
- **Fix:** Move the role to the agents.

```aol error AOL2023
module ref.errors

trait Careful {
  role "Check twice."
}
```

#### AOL2024

`requires` is followed by something other than `source` or `role`.

- **Severity:** error, from the parser.
- **Message:** `Expected 'source' or 'role' after 'requires', found '{word}'`
- **Cause:** In an application, `requires` names either a data source, written `requires source <name>: <Type>`, or a role, written `requires role <name>`. The parser reads the rest of the line as a source.
- **Fix:** Write `source` or `role`, as in `requires source news: Text`.

```aol error AOL2024
module ref.errors

application Briefing {
  requires feed news: Text
}
```

#### AOL2025

A workspace's source is not written in a form the parser knows.

- **Severity:** error, from the parser.
- **Message:** `Expected 'commit' after 'at' in workspace git source`
- **Message:** `Unsupported workspace source kind '{kind}' (expected 'git' or 'folder')`
- **Cause:** A source is `git "<url>" at commit "<sha>"` or `folder "<path>"`.
- **Fix:** Write one of those two forms.

```aol error AOL2025
module ref.errors

workspace Repo {
  source git "https://github.com/acme/shop" at "0123456789abcdef"
}
```

```aol error AOL2025
module ref.errors

workspace Repo {
  source zip "repo.zip"
}
```

#### AOL2026

A workspace holds something it cannot hold.

- **Severity:** error, from the parser.
- **Message:** `'{text}' is not a supported workspace member (expected 'source', 'image' or 'limits')`
- **Cause:** A workspace has a source, an image and limits, and nothing else.
- **Fix:** Remove the member, or move it to the command it belongs to.

```aol error AOL2026
module ref.errors

workspace Repo {
  source folder "./repo"
  timeout 5 minutes
}
```

#### AOL2027

A workspace has a limit the parser does not know.

- **Severity:** error, from the parser.
- **Message:** `Unknown workspace limit '{text}' (expected 'memory', 'disk' or 'files')`
- **Cause:** Processor time, output and run time are limits of a command, not of a workspace.
- **Fix:** Use `memory`, `disk` or `files`, or move the limit to the command.

```aol error AOL2027
module ref.errors

workspace Repo {
  source folder "./repo"
  limits { cpu 2 }
}
```

#### AOL2028

A command holds something it cannot hold.

- **Severity:** error, from the parser.
- **Message:** `'{text}' is not a supported command member (expected 'run', 'parameter', 'hosts', 'timeout' or 'limits')`
- **Cause:** The parser found another word in the command's body.
- **Fix:** Use one of the members in the message. An image belongs to the workspace.

```aol error AOL2028
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  image "sdk"
}
```

#### AOL2029

A command has a limit the parser does not know.

- **Severity:** error, from the parser.
- **Message:** `Unknown command limit '{text}' (expected 'cpu', 'memory', 'output' or 'timeout')`
- **Cause:** Disk space and the number of files are limits of the workspace.
- **Fix:** Use a limit in the message, or move the limit to the workspace.

```aol error AOL2029
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  limits { disk 1 GB }
}
```

#### AOL2030

An objective declares more than one outcome.

- **Severity:** error, from the parser.
- **Message:** `Objective '{name}' can declare only one outcome`
- **Cause:** A second outcome would replace the first.
- **Fix:** Keep one outcome in the objective.

```aol error AOL2030
module ref.errors

application Briefing {
  objective Produce achievement {
    outcome first = compose.output
    outcome second = compose.output
  }
}
```

#### AOL2099

Extra words after a reaction's guard.

- **Severity:** error, from the parser.
- **Message:** `Unexpected token '{text}' after expression`
- **Cause:** The runtime reports this when it reads a reaction's `where` guard from a package, and the guard is more than one expression. The runtime then warns that the guard cannot be evaluated, and the reaction never fires. `aos check` does not report this code. In a source file, extra words after a guard are reported as AOL2001, because the reaction's `{` is missing.
- **Fix:** Make the guard one expression. Join conditions with `&&` or `and`.

This example is the text of a guard, not a module:

```aol expression error AOL2099
event.scope == execution done
```

### Checking what declarations mean: AOL3001 to AOL3055

#### AOL3001

A type that does not exist, or the wrong number of type arguments.

- **Severity:** error, from the checker.
- **Message:** `Unresolved type '{type}'`
- **Message:** `'{type}' takes {expected} type argument(s), found {found}`
- **Cause:** A type must be built in, or declared in this module as a `type`, `artifact`, `enum` or `union`. The built-in types are `Bool`, `Int`, `Decimal`, `Text`, `Id`, `Url`, `Timestamp`, `Date`, `Duration`, `Money`, `Tokens`, `Percentage`, `Score` and `Bytes`. Types from imported modules are not resolved yet. `List`, `Set` and `Ref` take one type argument, and `Map` takes two.
- **Fix:** Correct the name, declare the type, or give the right number of type arguments.

```aol error AOL3001
module ref.errors

type Note {
  text: Txt
}
```

```aol error AOL3001
module ref.errors

type Note {
  tags: List<Text, Int>
}
```

#### AOL3002

A name declared twice.

- **Severity:** error, from the checker.
- **Message:** `'{name}' is already declared in this module`
- **Cause:** Types, artifacts, enums, unions, capabilities, contracts, evaluators, traits, agents and applications share one set of names in a module, so no two of them can have the same name.
- **Fix:** Rename one of them.

```aol error AOL3002
module ref.errors

type Note = Text
type Note = Int
```

#### AOL3003

A work item calls a capability that is not declared.

- **Severity:** error, from the checker.
- **Message:** `Work item '{work}' calls '{capability}', which is not a capability declared in this module`
- **Cause:** The name after `=` in a `work` item must be a capability declared in this module. Capabilities from other modules are not resolved yet.
- **Fix:** Declare the capability, or correct its name.

```aol error AOL3003
module ref.errors

agent Writer { role "You write." }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
  }
}
```

#### AOL3004

An agent provides a capability that is not declared.

- **Severity:** error, from the checker.
- **Message:** `Agent '{agent}' provides '{capability}', which is not a capability declared in this module`
- **Cause:** Each name after `provides` must be a capability declared in this module.
- **Fix:** Declare the capability, or correct its name.

```aol error AOL3004
module ref.errors

agent Writer {
  provides ComposeBrief
}
```

#### AOL3005

Work items that depend on each other in a cycle.

- **Severity:** error, from the checker.
- **Message:** `Work items in objective '{objective}' form a dependency cycle: {path}`
- **Cause:** A work item depends on another when it names it with `after`, or when its arguments use the other's result, such as `gather.output`. `after … soft` counts too. The dependencies in an objective must not form a cycle, or no work item could start.
- **Fix:** Remove one of the dependencies on the path the message shows.

```aol error AOL3005
module ref.errors

capability Step(text: Text) -> Text { effects none }

agent Worker { provides Step }

application Loop {
  objective Run achievement {
    work first = Step(second.output) by Worker
    work second = Step(first.output) by Worker
  }
}
```

#### AOL3006

An agent uses a name that is neither declared nor imported.

- **Severity:** warning, from the checker.
- **Message:** `Agent '{agent}' uses '{name}', which is neither declared nor imported in this module (cross-module capability resolution is not implemented yet)`
- **Cause:** Each name after `uses` should be declared in this module or imported. Names from other modules are not checked yet, so this is a warning.
- **Fix:** Import the tool, as in `import std.tools.web.Search as WebSearch`, or declare it.

```aol warning AOL3006
module ref.errors

agent Researcher {
  uses WebSearch
}
```

#### AOL3007

An agent extends an agent that is not declared.

- **Severity:** error, from the checker.
- **Message:** `Agent '{agent}' extends undeclared agent '{base}'`
- **Cause:** The name after `extends` must be an agent declared in this module.
- **Fix:** Declare the agent it extends, or correct the name.

```aol error AOL3007
module ref.errors

agent Reviewer extends Researcher {
  role "You review."
}
```

#### AOL3008

A work item is assigned to a name that is not a declared agent.

- **Severity:** warning, from the checker.
- **Message:** `Work item '{work}' is assigned to '{assignee}', which is not a declared agent (it may be a role name, which is not resolved yet)`
- **Cause:** The name after `by` is the agent that does the work, and `by any` lets the runtime choose. A role name is not resolved yet, so this is a warning.
- **Fix:** Name a declared agent, or write `by any`.

```aol warning AOL3008
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by editor
  }
}
```

#### AOL3009

`after` names a work item that is not in the objective.

- **Severity:** error, from the checker.
- **Message:** `Work item '{work}' declares 'after {other}', but '{other}' is not a work item in objective '{objective}'`
- **Cause:** `after` can name only work items in the same objective.
- **Fix:** Correct the name, or add that work item to the objective.

```aol error AOL3009
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
      after gather
  }
}
```

#### AOL3010

`accept` does not name a contract.

- **Severity:** error, from the checker.
- **Message:** `Work item '{work}' accepts '{name}', which is not a contract declared in this module`
- **Message:** `Work item '{work}': 'accept' needs a contract call such as accept MyContract(args)`
- **Cause:** `accept` takes a call to a contract declared in this module, or to an imported name, with the contract's arguments in brackets.
- **Fix:** Declare the contract, correct its name, or write it as a call.

```aol error AOL3010
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
      accept Review(topic)
  }
}
```

```aol error AOL3010
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
      accept 0.8
  }
}
```

#### AOL3011

A contract judges a different type from the one the work produces.

- **Severity:** error, from the checker.
- **Message:** `Contract '{contract}' is for '{subject}', but work item '{work}' produces '{type}'`
- **Cause:** A contract `for` a type can accept only work whose capability returns that type.
- **Fix:** Use a contract for the type the capability returns, or change what the capability returns.

```aol error AOL3011
module ref.errors

artifact Brief { title: Text }

capability ComposeBrief(topic: Text) -> Text { effects none }

contract BriefAcceptance for Brief {
  require size(subject.title) > 0
}

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
      accept BriefAcceptance()
  }
}
```

#### AOL3012

A contract is given the wrong number of arguments.

- **Severity:** error, from the checker.
- **Message:** `Contract '{contract}' takes {expected} argument(s), found {found}`
- **Cause:** The call after `accept` must pass one argument for each of the contract's parameters.
- **Fix:** Pass the arguments the contract declares.

```aol error AOL3012
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

contract Covers(topic: Text) for Text {
  require contains(subject, topic)
}

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
      accept Covers()
  }
}
```

#### AOL3013

A contract calls something that is not a known evaluator.

- **Severity:** warning, from the checker.
- **Message:** `Contract '{contract}' calls '{name}', which is not a declared or imported evaluator`
- **Cause:** A call in a criterion should be an evaluator declared in this module, an imported name, or a built-in function such as `size` or `contains`. Names from other modules are not checked yet, so this is a warning.
- **Fix:** Declare the evaluator, import it, or correct its name.

```aol warning AOL3013
module ref.errors

contract Cited for Text {
  require Coverage(subject) >= 0.9
}
```

#### AOL3014

An evaluator judges a different type from the contract's subject.

- **Severity:** error, from the checker.
- **Message:** `Evaluator '{evaluator}' judges '{type}', but contract '{contract}' is for '{subject}'`
- **Cause:** When a criterion passes `subject` as the first argument, the evaluator's first parameter must have the contract's subject type.
- **Fix:** Use an evaluator for that type, or change the evaluator's first parameter.

```aol error AOL3014
module ref.errors

artifact Brief { title: Text }

evaluator Coverage(subject: Text) -> Score
  implemented by dotnet "Acme.Quality.Coverage"

contract BriefAcceptance for Brief {
  require Coverage(subject) >= 0.9
}
```

#### AOL3015

A model evaluator has no rubric.

- **Severity:** error, from the checker.
- **Message:** `Model evaluator '{evaluator}' needs a 'rubric = ...' in its judged-by-model block`
- **Cause:** An evaluator that is `judged by model` must tell the judging model what to score, in `rubric = …`.
- **Fix:** Add the rubric.

```aol error AOL3015
module ref.errors

evaluator Tone(subject: Text) -> Score
  judged by model {
    model { require tier >= advanced }
  }
```

#### AOL3016

An evaluator is given the wrong number of arguments.

- **Severity:** error, from the checker.
- **Message:** `Evaluator '{evaluator}' takes {expected} argument(s), found {found}`
- **Cause:** A call to an evaluator in a criterion must pass one argument for each of its parameters.
- **Fix:** Pass the arguments the evaluator declares.

```aol error AOL3016
module ref.errors

evaluator Coverage(subject: Text) -> Score
  implemented by dotnet "Acme.Quality.Coverage"

contract Cited for Text {
  require Coverage(subject, 2) >= 0.9
}
```

#### AOL3020

A reaction names an agent that is not declared.

- **Severity:** error, from the checker.
- **Message:** `'switch' names agent '{agent}', which is not declared in this module`
- **Message:** `'assign' names agent '{agent}', which is not declared in this module`
- **Cause:** `switch` and `assign` must name an agent declared in this module.
- **Fix:** Declare the agent, or correct the name.

```aol error AOL3020
module ref.errors

application Briefing {
  on Budget.ThresholdReached {
    switch Writer to profile fast
  }
}
```

```aol error AOL3020
module ref.errors

capability ComposeBrief(topic: Text) -> Text { effects none }

agent Writer { provides ComposeBrief }

application Briefing {
  input topic: Text
  objective Produce achievement {
    work compose = ComposeBrief(topic) by Writer
  }
  on WorkItem.Failed {
    assign compose to Editor
  }
}
```

#### AOL3021

A reaction switches an agent to a profile it does not have.

- **Severity:** error, from the checker.
- **Message:** `Agent '{agent}' has no profile '{profile}'`
- **Cause:** `switch … to profile` must name a profile declared in that agent.
- **Fix:** Add the profile to the agent, or correct its name.

```aol error AOL3021
module ref.errors

agent Writer { role "You write." }

application Briefing {
  on Budget.ThresholdReached {
    switch Writer to profile fast
  }
}
```

#### AOL3022

A reaction listens for an event outside the standard catalog.

- **Severity:** warning, from the checker.
- **Message:** `Reaction listens for '{event}', which is not in the standard event catalog`
- **Cause:** The part of the event before the first `.` must be one of the event families the runtime knows, listed under [Applications](#applications). Events of other families are not in the standard catalog, so the reaction may never run.
- **Fix:** Use an event from a standard family, as in `on Budget.ThresholdReached`.

```aol warning AOL3022
module ref.errors

application Briefing {
  on Weather.Changed {
    suspend
  }
}
```

#### AOL3023

A reaction activates an objective that is not in the application.

- **Severity:** error, from the checker.
- **Message:** `'activate' names objective '{objective}', which is not in application '{application}'`
- **Cause:** `activate` must name an objective of the same application.
- **Fix:** Correct the name, or add the objective.

```aol error AOL3023
module ref.errors

application Briefing {
  on Objective.Completed {
    activate Publish
  }
}
```

#### AOL3024

A reaction names a work item that is not in the application.

- **Severity:** error, from the checker.
- **Message:** `'request revision' names work item '{work}', which is not in application '{application}'`
- **Message:** `'assign' names work item '{work}', which is not in application '{application}'`
- **Cause:** `assign` and `request revision of` must name a work item in one of the application's objectives.
- **Fix:** Correct the name, or add the work item.

```aol error AOL3024
module ref.errors

application Briefing {
  on WorkItem.Failed {
    request revision of draft
  }
}
```

```aol error AOL3024
module ref.errors

agent Writer { role "You write." }

application Briefing {
  on WorkItem.Failed {
    assign draft to Writer
  }
}
```

#### AOL3025

An agent declares a profile twice.

- **Severity:** error, from the checker.
- **Message:** `Agent '{agent}' declares profile '{profile}' more than once`
- **Cause:** Each profile of an agent must have its own name.
- **Fix:** Rename one profile, or merge the two.

```aol error AOL3025
module ref.errors

agent Writer {
  profile fast { model { require tier >= standard } }
  profile fast { model { prefer lowerCost } }
}
```

#### AOL3026

An agent uses a trait that is not declared.

- **Severity:** error, from the checker.
- **Message:** `Agent '{agent}' composes with trait '{trait}', which is not declared in this module`
- **Cause:** Each name after `with` must be a trait declared in this module.
- **Fix:** Declare the trait, or correct its name.

```aol error AOL3026
module ref.errors

agent Writer with Careful {
  role "You write."
}
```

#### AOL3027

A profile would allow more than its agent does.

- **Severity:** error, from the checker.
- **Message:** `Profile '{profile}' on agent '{agent}' would widen action '{action}' from '{from}' to '{to}' (ADR-0005: profiles never widen autonomy)`
- **Cause:** A profile can only narrow the rules the agent gets from itself, its traits and the agent it extends. From narrowest to widest, the verdicts are `deny`, `require approval` and `allow`.
- **Fix:** Remove the wider rule from the profile, or widen the rule in the agent itself.

```aol error AOL3027
module ref.errors

agent Writer {
  autonomy { deny publish }
  profile bold {
    autonomy { allow publish }
  }
}
```

#### AOL3028

A match arm names a case that no union declares.

- **Severity:** error, from the checker.
- **Message:** `'{case}' is not a case of any declared union`
- **Cause:** Each arm of a `match` names a case of a union declared in this module. The checker finds the union from the arms' case names, and checks matches only when the module declares at least one union.
- **Fix:** Correct the case name.

```aol error AOL3028
module ref.errors

union Verdict { Approved, Rejected(reason: Text) }

test "every arm names a case" {
  given verdict = { 'case': 'Approved' }
  expect match verdict {
    Approved -> true,
    Accepted -> false
  }
}
```

#### AOL3029

A match mixes cases from two unions.

- **Severity:** error, from the checker.
- **Message:** `Match arms reference cases from more than one declared union ({unions})`
- **Cause:** All the arms of one `match` must name cases of the same union.
- **Fix:** Split it into one `match` for each union, or correct the case names.

```aol error AOL3029
module ref.errors

union Verdict { Approved, Rejected }
union Stage { Draft, Final }

test "arms come from one union" {
  given verdict = { 'case': 'Approved' }
  expect match verdict {
    Approved -> true,
    Draft -> false
  }
}
```

#### AOL3030

A match does not cover every case.

- **Severity:** error, from the checker.
- **Message:** `Match on union '{union}' is not exhaustive; missing case(s): {cases}`
- **Cause:** A `match` must have an arm for every case of its union. There is no catch-all arm.
- **Fix:** Add an arm for each missing case.

```aol error AOL3030
module ref.errors

union Verdict { Approved, Rejected(reason: Text) }

test "every case is covered" {
  given verdict = { 'case': 'Approved' }
  expect match verdict {
    Approved -> true
  }
}
```

#### AOL3031

A contract asks for a waiver from a role that no application declares.

- **Severity:** warning, from the checker.
- **Message:** `Contract '{contract}' requests a waiver from role '{role}', which no application declares via 'requires role'`
- **Cause:** `request waiver from` names the role that may let failing work through. When the module's applications declare roles with `requires role`, the role should be one of them. The checker skips this when no application declares a role.
- **Fix:** Name a declared role, or add `requires role` for it to the application.

```aol warning AOL3031
module ref.errors

contract Reviewed for Text {
  require size(subject) > 0
  remediate {
    request waiver from legal
  }
}

application Briefing {
  requires role editor
}
```

#### AOL3032

A rule about asking a person does not say who answers.

- **Severity:** error, from the checker.
- **Message:** `The rule '{verdict} {action}' of {owner} must name who answers, written '{verdict} ask by role <role>' with an optional positive 'within 30m'`
- **Message:** `The rule 'require approval {action}' of {owner} has an unsupported ask qualifier`
- **Cause:** An agent may ask a person mid-run only when a rule names who answers: `allow ask by role editor`, with an optional deadline such as `within 30m`. `deny ask` needs no role. After `require approval ask`, only `by role` and `within` may follow.
- **Fix:** Name the role, as in `allow ask by role editor within 30m`.

```aol error AOL3032
module ref.errors

agent Helper {
  autonomy { allow ask }
}
```

```aol error AOL3032
module ref.errors

agent Helper {
  autonomy { require approval ask twice }
}
```

#### AOL3033

A `require approval` rule has no action, or a deadline the checker cannot read.

- **Severity:** error, from the checker.
- **Message:** `The rule 'require approval {action}' of {owner} needs an action and, if specified, a positive deadline such as 'within 30m'`
- **Cause:** `require approval` must name an action. A deadline after `within` is a whole number above zero and a unit: `ms`, `s`, `m`, `h` or `d`, written `30m` or `30 m`. In rules, `m` is minutes. The units of expressions, such as `min` and `hours`, are not accepted here.
- **Fix:** Name the action and write the deadline with one of those units, as in `require approval publish within 30m`.

```aol error AOL3033
module ref.errors

agent Helper {
  autonomy { require approval publish within 30 min }
}
```

#### AOL3034

A command names a workspace that is not declared.

- **Severity:** error, from the checker.
- **Message:** `Command '{name}' references workspace '{workspace}', which is not declared in this module`
- **Cause:** The name after `in` must be a workspace in the same module.
- **Fix:** Declare the workspace, or correct the name.

```aol error AOL3034
module ref.errors

command Test in Repo { run ["dotnet", "test"] }
```

#### AOL3035

A command's `run` is missing, or is not a list of a program and its arguments.

- **Severity:** error, from the checker.
- **Message:** `Command '{name}' must declare 'run ["program", ...]' as a non-empty list`
- **Message:** `Command '{name}': 'run' must be a list of program and arguments (e.g. ["dotnet", "test"]), not a single string or expression`
- **Message:** `Command '{name}': 'run' list must contain at least the program name`
- **Message:** `Command '{name}': the first element of 'run' must be a non-empty program string literal`
- **Message:** `Command '{name}': 'run' argument '{argument}' is not a declared parameter of this command`
- **Message:** `Command '{name}': each 'run' argument must be a string literal or a declared parameter name`
- **Cause:** The runtime starts a program with a list of arguments, not a line of shell text. The program is fixed text. Each argument is fixed text or the name of a parameter.
- **Fix:** Write each argument as its own item, as in `run ["dotnet", "test", filter]`, and declare each parameter.

```aol error AOL3035
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  timeout 5 minutes
}
```

```aol error AOL3035
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run "dotnet test"
}
```

```aol error AOL3035
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run []
}
```

```aol error AOL3035
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run [program]
  parameter program: Text matching "[a-z]+"
}
```

```aol error AOL3035
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", filter]
}
```

```aol error AOL3035
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", 5]
}
```

#### AOL3036

A command parameter has no type, or a type it cannot have.

- **Severity:** error, from the checker.
- **Message:** `Parameter '{name}' of command '{command}' must declare a type (for example ': Text')`
- **Message:** `Parameter '{name}' of command '{command}' has unsupported type '{type}' (expected Text, Int, Decimal or Bool)`
- **Cause:** A parameter becomes one argument of a program, so it is a single simple value.
- **Fix:** Give it the type `Text`, `Int`, `Decimal` or `Bool`.

```aol error AOL3036
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  parameter filter matching "[a-z]+"
}
```

```aol error AOL3036
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  parameter filter: Url matching "[a-z]+"
}
```

#### AOL3037

A command parameter has no pattern.

- **Severity:** error, from the checker.
- **Message:** `Parameter '{name}' of command '{command}' must declare a matching pattern (for example matching "^[a-z0-9_.-]+$")`
- **Cause:** The value comes from a model, so the command must say which values are allowed.
- **Fix:** Add `matching` and the narrowest pattern that works.

```aol error AOL3037
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  parameter filter: Text
}
```

#### AOL3038

A command parameter has a pattern that is not a valid regular expression.

- **Severity:** error, from the checker.
- **Message:** `Parameter '{name}' of command '{command}' has an invalid pattern regex: {reason}`
- **Cause:** The pattern is a .NET regular expression, and this one cannot be read.
- **Fix:** Correct the pattern. A backslash is written twice inside a string.

```aol error AOL3038
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  parameter filter: Text matching "[a-z"
}
```

#### AOL3039

A command declares a parameter twice.

- **Severity:** error, from the checker.
- **Message:** `Command '{name}' declares parameter '{parameter}' more than once`
- **Cause:** Two parameters of one command have the same name.
- **Fix:** Remove one, or rename it.

```aol error AOL3039
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  parameter filter: Text matching "[a-z]+"
  parameter filter: Text matching "[0-9]+"
}
```

#### AOL3040

A limit is not a usable amount, or is past the platform maximum.

- **Severity:** error, from the checker.
- **Message:** `{owner} {name} limit must be a positive size quantity (such as '4 GB' or '64 KB')`
- **Message:** `{owner} {name} limit ({size} bytes) exceeds the platform maximum ({maximum} bytes)`
- **Message:** `Workspace '{name}' file-count limit must be a positive whole number`
- **Message:** `Workspace '{name}' file-count limit {count} exceeds the platform maximum of {maximum}`
- **Message:** `Command '{name}' timeout must be a positive duration (for example '10 minutes')`
- **Message:** `Command '{name}' timeout {timeout} exceeds the platform maximum of {maximum}`
- **Message:** `Command '{name}' CPU limit must be a positive number of cores`
- **Message:** `Command '{name}' CPU limit {cpu} exceeds the platform maximum of {maximum} cores`
- **Cause:** A size needs a unit such as `MB` or `GB`, a timeout a unit such as `minutes`, and a file count is a plain whole number. The maximums are under [Workspaces and commands](#workspaces-and-commands).
- **Fix:** Write the amount with its unit, within the maximum.

```aol error AOL3040
module ref.errors

workspace Repo {
  source folder "./repo"
  limits { disk 10 }
}
```

```aol error AOL3040
module ref.errors

workspace Repo {
  source folder "./repo"
  limits { disk 60 GB }
}
```

```aol error AOL3040
module ref.errors

workspace Repo {
  source folder "./repo"
  limits { files 1.5 }
}
```

```aol error AOL3040
module ref.errors

workspace Repo {
  source folder "./repo"
  limits { files 300000 }
}
```

```aol error AOL3040
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  timeout 10
}
```

```aol error AOL3040
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  timeout 2 hours
}
```

```aol error AOL3040
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  limits { cpu 0 }
}
```

```aol error AOL3040
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  limits { cpu 32 }
}
```

#### AOL3041

A workspace has no source, or an empty one.

- **Severity:** error, from the checker.
- **Message:** `Workspace '{name}' must declare a 'source' (git at a pinned commit, or folder)`
- **Message:** `Workspace '{name}' git source needs a non-empty repository URL`
- **Message:** `Workspace '{name}' folder source needs a non-empty path`
- **Cause:** A workspace starts as a copy of something, so it must say what.
- **Fix:** Add a `source` with a repository or a folder.

```aol error AOL3041
module ref.errors

workspace Repo {
  limits { disk 1 GB }
}
```

```aol error AOL3041
module ref.errors

workspace Repo {
  source git "" at commit "0123456789abcdef"
}
```

```aol error AOL3041
module ref.errors

workspace Repo {
  source folder ""
}
```

#### AOL3042

A git source is not pinned to a commit.

- **Severity:** error, from the checker.
- **Message:** `Workspace '{name}' git source must pin a commit SHA (7 to 64 hex characters)`
- **Cause:** A branch or a tag can move, so the same application could start from other files tomorrow.
- **Fix:** Write the commit, as in `at commit "0123456789abcdef0123456789abcdef01234567"`. The full SHA is safest.

```aol error AOL3042
module ref.errors

workspace Repo {
  source git "https://github.com/acme/shop" at commit "main"
}
```

#### AOL3043

A command starts a shell.

- **Severity:** warning, from the checker.
- **Message:** `Command '{name}' declares a free shell '{program}'; prefer a fixed program with typed parameters`
- **Cause:** A shell can run anything, so allowing the command allows everything the shell can do.
- **Fix:** Declare the program you need instead. If the application truly needs a shell, keep the pattern narrow and require approval.

```aol warning AOL3043
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["bash", "-c", "ls"]
}
```

#### AOL3044

A command's `hosts` is not a list of exact host names.

- **Severity:** error, from the checker.
- **Message:** `Command '{name}': 'hosts' must be a list of hostnames (e.g. ["api.nuget.org"])`
- **Message:** `Command '{name}': each entry in 'hosts' must be an exact host name such as "api.nuget.org", without a wildcard, a port or an IP address`
- **Cause:** A wildcard or an address could reach more than the command needs, such as the private address where a cloud machine keeps its credentials.
- **Fix:** List each host by its full name.

```aol error AOL3044
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  hosts "api.nuget.org"
}
```

```aol error AOL3044
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
  hosts ["*.nuget.org"]
}
```

#### AOL3045

A workspace image is not pinned by its digest.

- **Severity:** error, from the checker.
- **Message:** `Workspace '{name}' must pin its image by digest, written 'name@sha256:' and 64 lowercase hex characters`
- **Cause:** A tag such as `latest` can point to another image tomorrow.
- **Fix:** Write the digest after the name.

```aol error AOL3045
module ref.errors

workspace Repo {
  source folder "./repo"
  image "ubuntu:latest"
}
```

#### AOL3046

A `run`, `read` or `write` rule names something that is not declared.

- **Severity:** error, from the checker.
- **Message:** `A '{verb}' rule of {owner} names {kind} '{name}', which is not declared in this module`
- **Cause:** `run` takes a command, and `read` and `write` take a workspace. A mistyped `deny` would otherwise deny nothing.
- **Fix:** Correct the name, or declare what it names.

```aol error AOL3046
module ref.errors

workspace Repo { source folder "./repo" }

command Test in Repo {
  run ["dotnet", "test"]
}

agent Coder {
  autonomy { deny run Tset }
}
```

#### AOL3047

An outcome is not a direct reference to the output of a work item in the same objective.

- **Severity:** error, from the checker.
- **Message:** `Outcome '{name}' must name a work item's output in objective '{objective}', such as compose.output`
- **Cause:** The outcome cannot be a literal, a computed expression or an output from another objective.
- **Fix:** Use `<work>.output` for an item declared in this objective.

```aol error AOL3047
module ref.errors

application Briefing {
  objective Produce achievement {
    outcome brief = "No work produced this"
  }
}
```

#### AOL3048

A contract argument does not name a value the runtime can supply.

- **Severity:** error, from the checker.
- **Message:** `{owner}: a contract argument must name {which} work item's output in this objective or the application's only input without a default`
- **Cause:** Acceptance contracts cannot take literals, computed expressions, unavailable outputs or defaulted inputs.
- **Fix:** Pass a direct work output or the application's sole input without a default. For the work gate's own draft, use `subject` in the contract.

```aol error AOL3048
module ref.errors

capability Compose(question: Text) -> Text { effects none }
contract Answers(question: Text) for Text { require contains(subject, question) }

application Briefing {
  input question: Text
  input backup: Text = "Default goal"
  objective Produce achievement {
    work compose = Compose(question) by any
    outcome brief = compose.output accept Answers(backup)
  }
}
```

#### AOL3049

A field that the result does not have.

- **Severity:** error, from the checker.
- **Message:** `{owner} reads '{argument}', but the result is 'Text', which has no fields`
- **Message:** `{owner} reads '{argument}', but {reason}`
- **Cause:** An argument such as `read.output.total` names one field of a work item's result, and a criterion's argument such as `subject.sections` names one field of what the contract judges. Every name after the first must be a field of a record. `Text` has no fields. An item of a list, a value of a map and a field of a union's case cannot be read by name.
- **Fix:** Correct the name: the message lists the fields. To read a field of a result that is `Text`, declare a record as the capability's return type.

```aol error AOL3049
module ref.errors

artifact Invoice { supplier: Text  total: Decimal }
capability ReadInvoice(document: Text) -> Invoice { effects none }
capability Pay(total: Decimal) -> Text { effects none }
agent Clerk { role "You handle invoices." provides ReadInvoice, Pay }

application Payments {
  input document: Text
  objective Produce achievement {
    work read = ReadInvoice(document) by Clerk
    work pay = Pay(read.output.totl) by Clerk
  }
}
```

```aol error AOL3049
module ref.errors

artifact Invoice { supplier: Text  total: Decimal }
capability ReadInvoice(document: Text) -> Text { effects none }
capability Pay(total: Decimal) -> Text { effects none }
agent Clerk { role "You handle invoices." provides ReadInvoice, Pay }

application Payments {
  input document: Text
  objective Produce achievement {
    work read = ReadInvoice(document) by Clerk
    work pay = Pay(read.output.total) by Clerk
  }
}
```

#### AOL3050

A field of the wrong type, or one that may be absent.

- **Severity:** error, from the checker.
- **Message:** `{owner} gives '{argument}', which is '{type}', to the parameter '{parameter}', which is '{wanted}'`
- **Message:** `{owner} gives '{argument}', which may be absent, to the parameter '{parameter}', which needs a value. Write its type as '{wanted}?', or make the field required`
- **Cause:** The field must have the parameter's type. Another name for a type is the same type. A type with a `where` rule can be given where the plain type is asked for, but not the other way round. A field is optional when its type ends in `?`, or when a record around it is optional.
- **Fix:** Read a field of the right type, or change the parameter's type.

```aol error AOL3050
module ref.errors

artifact Invoice { supplier: Text  total: Decimal? }
capability ReadInvoice(document: Text) -> Invoice { effects none }
capability Pay(total: Decimal) -> Text { effects none }
agent Clerk { role "You handle invoices." provides ReadInvoice, Pay }

application Payments {
  input document: Text
  objective Produce achievement {
    work read = ReadInvoice(document) by Clerk
    work pay = Pay(read.output.total) by Clerk
  }
}
```

```aol error AOL3050
module ref.errors

artifact Invoice { supplier: Text  total: Decimal }
capability ReadInvoice(document: Text) -> Invoice { effects none }
capability Pay(total: Decimal) -> Text { effects none }
agent Clerk { role "You handle invoices." provides ReadInvoice, Pay }

application Payments {
  input document: Text
  objective Produce achievement {
    work read = ReadInvoice(document) by Clerk
    work pay = Pay(read.output.supplier) by Clerk
  }
}
```

#### AOL3051

An argument works something out from a result.

- **Severity:** error, from the checker.
- **Message:** `{owner} is given '{argument}'. An argument names a whole result or one field of it, such as {example}, and works nothing out`
- **Cause:** An argument can name a result or a field of it. It cannot calculate, call a function, or take one item of a list.
- **Fix:** Pass the whole result or the field, and let the agent or the evaluator do the rest. Or add the value as a field of the result.

```aol error AOL3051
module ref.errors

type Line { text: Text  amount: Decimal }
artifact Invoice { lines: List<Line> }
capability ReadInvoice(document: Text) -> Invoice { effects none }
capability Pay(lines: Int) -> Text { effects none }
agent Clerk { role "You handle invoices." provides ReadInvoice, Pay }

application Payments {
  input document: Text
  objective Produce achievement {
    work read = ReadInvoice(document) by Clerk
    work pay = Pay(size(read.output.lines)) by Clerk
  }
}
```

#### AOL3052

A type that no answer can have.

- **Severity:** error, from the checker.
- **Message:** `'{type}' names the field '{field}' more than once`
- **Message:** `No answer can be checked against the result type of '{capability}': {reason}`
- **Cause:** An agent's answer is checked against the result type of the capability its work calls. That type cannot have a `Ref`, because a model cannot know a version and its hash, or a `Map` whose keys are not written as text. A default must fit its own type.
- **Fix:** Name each field once. Replace a `Ref` with the value itself or an `Id`, and use `Text` keys in a `Map`.

```aol error AOL3052
module ref.errors

artifact Invoice { supplier: Text  total: Decimal  total: Int }
```

```aol error AOL3052
module ref.errors

artifact Report { counts: Map<Int, Text> }
capability Count(document: Text) -> Report { effects none }
agent Clerk { role "You count." provides Count }

application Counting {
  input document: Text
  objective Produce achievement {
    work count = Count(document) by Clerk
  }
}
```

#### AOL3053

A `where` rule that no value can meet.

- **Severity:** error, from the checker.
- **Message:** `The rule of {owner} can never be met: {problem}`
- **Cause:** A rule sees only its own value, as `value` or by the field's name, and the members of enums. A rule with another name, with a function that rules do not have, with a unit that does not match, or that does not give true or false can never be met, so no answer would fit the type.
- **Fix:** Correct the name or the unit. To compare two fields with each other, use a contract. `Tokens` and `Percentage` need their unit, as in `size <= 1000 tokens`.

```aol error AOL3053
module ref.errors

artifact Invoice {
  supplier: Text where size(nam) <= 80
  total: Decimal
}
```

#### AOL3054

An attempt limit is below 1, or too large to keep.

- **Severity:** error, from the parser or the checker.
- **Message:** `Attempt limit must be at least 1, found {n}`
- **Message:** `Attempt limit in policy '{name}' must be at least 1, found {n}`
- **Message:** `Attempt limit must be a whole number from 1 to {max}, found {n}`
- **Cause:** `attempts max N` counts the total tries of one model call. `N` must be from 1 to 2,147,483,647. A larger number is refused instead of being cut down.
- **Fix:** Write a whole number of at least 1, such as `attempts max 2`.

```aol error AOL3054
module ref.errors

application Briefing {
  attempts max 0
}
```

```aol error AOL3054
module ref.errors

application Briefing {
  policy Strict {
    attempts max -1
  }
}
```

```aol error AOL3054
module ref.errors

application Briefing {
  attempts max 4294967297
}
```

#### AOL3055

An application or a policy declares `attempts max` more than once.

- **Severity:** error, from the parser.
- **Message:** `Application '{name}' declares 'attempts max' more than once`
- **Message:** `Policy '{name}' declares 'attempts max' more than once`
- **Cause:** One application, and each policy, holds at most one attempt limit.
- **Fix:** Keep one `attempts max` clause and remove the others.

```aol error AOL3055
module ref.errors

application Briefing {
  attempts max 2
  attempts max 3
}
```

```aol error AOL3055
module ref.errors

application Briefing {
  policy Strict {
    attempts max 2
    attempts max 1
  }
}
```

## Appendix: where each rule is in the compiler

The lexer is [`Lexer.cs`](../../src/AgentOS.Language/Syntax/Lexer.cs) and the parser is [`Parser.cs`](../../src/AgentOS.Language/Syntax/Parser.cs). Each lexing and parsing method is listed with the rules it implements. The test fails when a method is missing from this table, or when a rule is missing from the table or the grammar, so a change to the compiler shows up here.

| Method | Rules |
|---|---|
| `LexIdentifierOrKeyword` | `Identifier`, `Keyword` |
| `LexNumber` | `IntLiteral`, `DecimalLiteral`, `magnitude` |
| `LexStringLiteral` | `StringLiteral`, `escape` |
| `LexTripleQuotedString` | `TripleQuotedString` |
| `LexLineComment` | `LineComment`, `DocComment` |
| `LexBlockComment` | `BlockComment` |
| `LexPunctuation` | `Punctuation` |
| `Parse` | `moduleFile` |
| `ParseStandaloneExpression` | `expression` |
| `ParseModuleFile` | `moduleFile` |
| `ParseQualifiedName` | `qualifiedName` |
| `ParseImport` | `import` |
| `ParseDeclaration` | `declaration` |
| `ParseTypeDecl` | `typeDecl` |
| `ParseArtifactDecl` | `artifactDecl` |
| `ParseFieldList` | `fieldList` |
| `ParseEnumDecl` | `enumDecl` |
| `ParseUnionDecl` | `unionDecl`, `unionCase` |
| `ParseUnionCaseField` | `unionCaseField` |
| `ParseTypeRef` | `typeRef` |
| `ParseCapabilityDecl` | `capabilityDecl` |
| `ParseEffectClass` | `effectClass` |
| `ParseParameterList` | `parameterList` |
| `ParseParameter` | `parameter` |
| `ParseTraitDecl` | `traitDecl` |
| `ParseAgentDecl` | `agentDecl`, `agentMember` |
| `ParseModelBinding` | `modelBlock` |
| `ParseComparisonTail` | `comparisonTail` |
| `ParseAutonomyBlock` | `ruleBlock`, `rule`, `ruleWords` |
| `ParseAgentProfile` | `agentProfile` |
| `ParsePolicy` | `policyDecl` |
| `ParseAttemptsLimit` | `attemptsLimit` |
| `ParseSingleAutonomyRule` | `rule`, `ruleWords` |
| `ParseReaction` | `reaction`, `eventPattern` |
| `ParseCommand` | `command` |
| `ParseEvaluatorDecl` | `evaluatorDecl`, `evaluatorBody` |
| `ParseContractDecl` | `contractDecl` |
| `ParseCriterion` | `criterion` |
| `ParseRemediateBlock` | `remediateBlock`, `remediationStep` |
| `ParseApplicationDecl` | `applicationDecl`, `applicationMember` |
| `ParseRequiresDecl` | `requiresDecl` |
| `ParseInputDecl` | `inputDecl` |
| `ParseOutputDecl` | `outputDecl` |
| `ParseConfigDecl` | `configDecl` |
| `ParseBudgetDecl` | `budgetDecl`, `budgetLimit` |
| `ParseSpaceDecl` | `spaceDecl` |
| `ParseObjectiveDecl` | `objectiveDecl`, `objectiveKind`, `outcomeDecl` |
| `ParseWorkDecl` | `workDecl`, `workClause` |
| `ParseTestDecl` | `testDecl` |
| `ParseWorkspaceDecl` | `workspaceDecl`, `workspaceMember` |
| `ParseWorkspaceLimits` | `workspaceLimits` |
| `ParseCommandDecl` | `commandDecl`, `commandMember` |
| `ParseCommandLimits` | `commandLimits` |
| `ParseGiven` | `givenStmt` |
| `ParseExpression` | `expression` |
| `ParseTernary` | `ternary` |
| `ParseCoalesce` | `coalesce` |
| `ParseOr` | `orExpr` |
| `ParseAnd` | `andExpr` |
| `ParseEquality` | `equality` |
| `ParseRelational` | `relational` |
| `ParseRangeOperand` | `rangeOperand` |
| `ParseAdditive` | `additive` |
| `ParseMultiplicative` | `multiplicative` |
| `ParseUnary` | `unary` |
| `ParsePostfix` | `postfix`, `callOrPrimary`, `postfixOp`, `memberName` |
| `ParseMatchExpr` | `matchExpr` |
| `ParseMatchArm` | `matchArm` |
| `ParseArgumentList` | `argumentList` |
| `ParsePrimary` | `primary`, `name`, `number`, `unit`, `unitWord`, `listLiteral`, `mapLiteral` |
| `ParseMapEntry` | `mapEntry` |
