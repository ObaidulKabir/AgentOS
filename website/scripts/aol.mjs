import GithubSlugger from "github-slugger";
import { resolveLink } from "./release.mjs";

// One plain-text address with all of AOL, for AI agents (ADR-0054: plain-text versions of key pages).
export const aolRoute = "/aol.txt";

const guideFile = "docs/language/aol-guide.md";
const referenceFile = "docs/language/aol-reference.md";

// What AOL can do, each with the guide section that explains it. A release whose guide lacks the section does not claim it.
const abilities = [
  ["Data", "Records, artifacts, enums, lists, sets, maps and optional values, with conditions a value must meet (`where`)."],
  ["Unions and match", "Values that are one of several cases, and a `match` that must cover every case."],
  ["Capabilities and agents", "Typed capabilities with declared effects, and agents with a role, tools, model requirements and rules for what they may do (`allow`, `deny`, `require approval`)."],
  ["Answers that must fit their type", "An answer is published only when it fits the type its capability declares, and a later step can use one field of it."],
  ["Traits", "Rules and model requirements that several agents share."],
  ["Evaluators and contracts", "Quality gates: checks by code or by a model judge that a result must pass, and what may happen after a failure."],
  ["Declaring an outcome contract", "A contract on the final result, which must pass before the execution completes."],
  ["The application", "Inputs, budgets, shared spaces, policies, reactions to events, and objectives made of work items that depend on each other."],
  ["Expressions and tests", "Expressions in the style of CEL, and `test` declarations that run without a model."],
  ["Give agents tools", "Connecting agents to HTTP and MCP tools when a program runs."],
  ["Let agents run commands", "Declared commands, such as a build or a test run, inside a sandbox."],
  ["Use AOL in Cursor or Claude Code", "`aos mcp`, a local server that lets a coding agent search the rules and check, format and test AOL."],
];

const headings = (markdown) => outsideCode(markdown).flatMap((line) => /^#{2,3} (.+?)\s*$/.exec(line ?? "")?.[1] ?? []);

// The document's lines, with null for each line of a fenced code block.
function outsideCode(markdown) {
  let fence = null;
  return markdown.split("\n").map((line) => {
    const mark = /^\s*(`{3,}|~{3,})/.exec(line)?.[1];
    if (fence) {
      if (mark?.startsWith(fence)) fence = null;
      return null;
    }
    if (mark) fence = mark;
    return mark ? null : line;
  });
}

/** The whole text, or null when there is no release or it has no AOL documents. */
export function aolText(release, { productName, domain }) {
  if (![guideFile, referenceFile].every((file) => release?.routes.has(file))) return null;
  const [guide, reference] = [guideFile, referenceFile].map((file) => release.read(file).replace(/\r\n/g, "\n").trim());
  const titles = new Map([[guideFile, guide], [referenceFile, reference]]
    .map(([file, text]) => [release.routes.get(file), `#${new GithubSlugger().slug(/^# (.+)$/m.exec(text)?.[1] ?? "")}`]));

  // Relative links would lead nowhere from here: a link to either document stays in this file, any other gets a full address.
  const withFullLinks = (file, markdown) => {
    const text = outsideCode(markdown);
    return markdown.split("\n").map((line, index) => text[index] === null ? line
      : line.replace(/\]\(([^()\s]+)\)/g, (_, href) => {
        const target = resolveLink(release, file, href);
        const [, page, anchor] = /^([^#]*)(#.*)?$/.exec(target);
        return `](${titles.has(page) ? anchor ?? titles.get(page) : target.startsWith("/") ? new URL(target, domain) : target})`;
      })).join("\n");
  };

  const sections = new Set(headings(guide));
  return `# AOL for AI agents: the whole language in one file

AOL is the language of ${productName}. An AOL program declares agents, what they may do, their work, its limits, and how the results are accepted. This file is everything ${release.tag} documents about AOL. It is built from that release, and this address always has the newest release.

- This file: ${new URL(aolRoute, domain)}
- Install the \`aos\` command, version ${release.version}: ${new URL("/get-started/", domain)}
- Source of this text: ${release.repositoryUrl}/tree/${release.commit}/docs/language

## How to use this file

1. Write one module in one \`.aol\` file.
2. Run \`aos check file.aol\` and fix the first problem first. \`aos test file.aol\` runs its \`test\` declarations. Neither calls a model.
3. Where the text says \`dotnet run --project src/AgentOS.Cli --\`, use \`aos\`.
4. A run applies less than the language can declare. Before you promise a behaviour, read "What is not in the compiler yet" at the end of Part 1.

Part 1 is the guide, by example. Part 2 is the reference: grammar, keywords, then every error code with its cause and fix. The error codes are near the end, so a tool that cuts long pages short loses those before the grammar.

## What AOL can do

${abilities.filter(([section]) => sections.has(section)).map(([section, text]) => `- **${section}.** ${text}`).join("\n")}

Each name in bold is a section of Part 1.

---

Part 1 of 2: the guide

${withFullLinks(guideFile, guide)}

---

Part 2 of 2: the reference

${withFullLinks(referenceFile, reference)}
`;
}
