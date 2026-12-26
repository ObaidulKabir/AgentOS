# AOL language reference

This is the reference for AOL's syntax: every token, every grammar rule and every keyword the compiler accepts. To learn the language, start with the [guide](aol-guide.md), which teaches it by example. The [language architecture](../architecture/02-aol-language.md) is the larger design, and much of it is not built yet. [Not in the compiler yet](#not-in-the-compiler-yet) lists what is missing.

There are no language editions yet: the package files that would declare one are not implemented. This reference is therefore normative for the compiler in this repository, at the same commit. If the two disagree, one of them has a bug. A test, [`LanguageReferenceTests`](../../tests/AgentOS.Language.Tests/LanguageReferenceTests.cs), checks the parts that can drift:

- the keyword table lists exactly the lexer's keywords;
- each keyword's status matches the parser;
- the appendix names every parsing method in the lexer and parser, and every grammar rule;
- every complete example below compiles.

To check a file, run `aos check file.aol`, or from the repository root:

```text
dotnet run --project src/AgentOS.Cli -- check path/to/file.aol
```

`aos check` parses the file, then checks it. The grammar here is what the parser accepts. The checker then reports what the grammar cannot express, such as a name that is not declared or an agent that does not provide the capability its work calls. Each problem is reported with an error code. [Error codes](#error-codes) will list them.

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

**Quantities.** In an expression, a number followed on the same line by a unit word is one quantity: `2 USD`, `30 min`, `128k tokens`, `1.5 hours`. The unit words are `USD`, `EUR`, `GBP`, `tokens`, `min`, `sec`, `hour`, `hours`, `day`, `days` and `ms`. A `%` written directly after a number, with no space, makes a percentage: `80%`. With a space, `80 % 7` is the remainder operator.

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
                | evaluatorDecl | applicationDecl | testDecl ) ;
```

An import is recorded, but it is not resolved against another file yet. `public` is accepted before every declaration. It is recorded on `type`, `artifact`, `enum`, `union`, `capability`, `agent`, `contract` and `evaluator`, and has no effect on `trait`, `application` and `test`.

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
- **`where`** belongs to the type: it refines the type with a condition, and it comes before a field's default, as in `score: Int where score >= 0 = 1`. In an alias such as `type ShortTitle = Text where size(value) <= 120`, the refined value is called `value`.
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

- The first word is the action, such as `call`, `publish`, `spend` or `delegate`. `call X` is the separate action of calling capability `X`.
- `ask by role R` lets the agent ask a person holding role `R`. It may end with a deadline, `within 30m`.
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

**Contracts.** A contract gates one type. Inside it, `subject` is the value being judged.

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
                  | spaceDecl | objectiveDecl | policyDecl | reaction ;
requiresDecl    = "requires" ( "role" Identifier | "source" Identifier ":" typeRef ) ;
inputDecl       = "input" Identifier ":" typeRef [ "=" expression ] ;
outputDecl      = "output" Identifier ":" typeRef [ "=" expression ] ;
configDecl      = "config" Identifier ":" typeRef [ "=" expression ] ;
budgetDecl      = "budget" "{" { budgetLimit | "warn" "at" expression } "}" ;
budgetLimit     = Identifier ( "<=" | ">=" ) expression ;
spaceDecl       = "space" Identifier Identifier "{" { "members" Identifier { "," Identifier } } "}" ;
objectiveDecl   = "objective" Identifier objectiveKind "{" { workDecl | outcomeDecl } "}" ;
objectiveKind   = "achievement" | "maintenance" | "optimization" | "reactive" ;
outcomeDecl     = "outcome" Identifier "=" expression ;
workDecl        = "work" Identifier "=" Identifier "(" argumentList ")" "by" Identifier { workClause } ;
workClause      = "after" Identifier [ "soft" ] | "accept" expression ;
policyDecl      = "policy" Identifier ruleBlock ;
reaction        = "on" eventPattern [ "where" expression ] "{" { command } "}" ;
eventPattern    = Identifier { "." ( Identifier | "*" ) } ;
command         = "switch" Identifier "to" "profile" Identifier
                | "notify" Identifier
                | "activate" Identifier
                | "assign" Identifier "to" Identifier
                | ( "cancel" | "suspend" | "resume" | "reoptimize" ) [ Identifier ]  (* the argument only on the same line *)
                | "request" "revision" "of" Identifier ;
```

**Inputs, outputs and config.** `input`, `output` and `config` each declare a name, a type and an optional value.

**Spaces.** A space's second name is its collaboration pattern, such as `directed`.

**Work.** `work name = Capability(arguments) by Agent` calls a capability and assigns the call to an agent.

- Naming an earlier item's result, as in `gather.output`, makes the item depend on it.
- `after gather` adds the dependency explicitly. `after gather soft` is accepted and stored as an ordinary `after`.
- `accept` names the contract that gates the item's output.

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
unitWord        = "USD" | "EUR" | "GBP" | "tokens" | "min" | "sec" | "hour" | "hours" | "day" | "days" | "ms" ;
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

This section is being written: AOS-W-AOL-REFERENCE-ERRORS lists every code the compiler reports, with its cause and fix. Until then, `aos check` prints each problem with its code and message, as in `error AOL2001: Expected CloseBrace to close the record type body, found Comma ','`.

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
