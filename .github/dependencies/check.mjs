// The part of the dependency policy (ADR-0061) that NuGet does not check itself: every project has a lock file, every
// version is exact, and every locked package has an allowed licence or a recorded exception. NuGet checks the rest during
// restore: locked versions and known vulnerabilities (Directory.Packages.props).
//
// Run after a restore, which puts the packages on this machine: node .github/dependencies/check.mjs

import { existsSync, readdirSync, readFileSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, join, relative } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));

/** Whether an SPDX expression can be met with allowed licences only: any side of an OR, both sides of an AND. */
export function isAllowed(expression, allowed) {
  const tokens = expression.match(/[()]|[^\s()]+/g) ?? [];
  let at = 0;
  const any = () => {
    let ok = all();
    while (tokens[at] === "OR") { at++; ok = all() || ok; }
    return ok;
  };
  const all = () => {
    let ok = one();
    while (tokens[at] === "AND") { at++; ok = one() && ok; }
    return ok;
  };
  const one = () => {
    if (tokens[at] !== "(") return allowed.includes(tokens[at++]);
    at++;
    const ok = any();
    return tokens[at++] === ")" && ok;
  };
  const ok = any();
  return ok && at === tokens.length; // Anything left over, such as "WITH ...", is not understood, so not allowed.
}

/** What a package's .nuspec says about its licence. Only an SPDX expression can be checked; the rest needs a person. */
export function licenceIn(nuspec) {
  const text = nuspec.replace(/<!--[\s\S]*?-->/g, "");
  const licence = text.match(/<license\s+type="(\w+)"[^>]*>([^<]+)<\/license>/);
  if (licence?.[1] === "expression") return { expression: licence[2].trim() };
  if (licence) return { unclear: `a licence file, ${licence[2].trim()}` };
  const url = text.match(/<licenseUrl>([^<]+)<\/licenseUrl>/);
  return { unclear: url ? `a link, ${url[1].trim()}` : "no licence" };
}

/** Every package in a lock file, indirect ones too, as "id/version" in lower case (NuGet ids ignore case). */
export function packagesIn(lock) {
  return Object.values(lock.dependencies)
    .flatMap(Object.entries)
    .filter(([, entry]) => entry.type !== "Project")
    .map(([id, entry]) => `${id}/${entry.resolved}`.toLowerCase());
}

/** Central versions that are ranges, floating or missing. */
export function inexactVersions(props) {
  return [...props.replace(/<!--[\s\S]*?-->/g, "").matchAll(/<PackageVersion\s[^>]*>/g)]
    .map(([tag]) => tag)
    .filter((tag) => !/\sVersion="\d+(\.\d+){1,3}(-[\w.-]+)?"/.test(tag))
    .map((tag) => tag.match(/Include="([^"]+)"/)?.[1] ?? tag);
}

const projectsUnder = (folder) =>
  existsSync(folder)
    ? readdirSync(folder, { recursive: true })
        .filter((path) => path.endsWith(".csproj") && !/(^|[\\/])(bin|obj)[\\/]/.test(path))
        .map((path) => join(folder, path))
    : [];

/** Checks a repository. Returns the problems, in words for the person who has to fix them. */
export function check({ root, packageFolder, policy }) {
  const problems = [];
  const usedBy = new Map();

  for (const id of inexactVersions(readFileSync(join(root, "Directory.Packages.props"), "utf8")))
    problems.push(`${id}: give one exact version in Directory.Packages.props, not a range.`);

  for (const project of ["src", "tests"].flatMap((folder) => projectsUnder(join(root, folder)))) {
    const name = relative(root, project).replaceAll("\\", "/");
    const lock = join(dirname(project), "packages.lock.json");
    if (!existsSync(lock)) {
      problems.push(`${name}: no packages.lock.json beside it. Run dotnet restore and commit the file.`);
      continue;
    }
    for (const key of packagesIn(JSON.parse(readFileSync(lock, "utf8"))))
      usedBy.set(key, usedBy.get(key) ?? name);
  }

  const exceptions = new Map();
  for (const entry of policy.exceptions) {
    const missing = ["package", "version", "licence", "reason", "approval"].filter((field) => !entry[field]?.trim());
    if (missing.length > 0) {
      problems.push(`Exception for ${entry.package ?? "a package"}: missing ${missing.join(", ")}.`);
      continue;
    }
    const key = `${entry.package}/${entry.version}`.toLowerCase();
    if (!usedBy.has(key)) problems.push(`Exception for ${key}: nothing uses that version. Remove it.`);
    exceptions.set(key, entry);
  }

  for (const [key, project] of [...usedBy].sort()) {
    if (exceptions.has(key)) continue;
    const [id, version] = key.split("/");
    const nuspec = join(packageFolder, id, version, `${id}.nuspec`);
    if (!existsSync(nuspec)) {
      problems.push(`${key} (${project}): not on this machine, so its licence is unknown. Run dotnet restore first.`);
      continue;
    }
    const { expression, unclear } = licenceIn(readFileSync(nuspec, "utf8"));
    if (unclear) problems.push(`${key} (${project}): gives ${unclear}. A person must read it and record an exception.`);
    else if (!isAllowed(expression, policy.allowed))
      problems.push(`${key} (${project}): licence ${expression} is not allowed. The owner must approve an exception.`);
  }

  return { problems, packages: usedBy.size };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { problems, packages } = check({
    root: join(here, "..", ".."),
    packageFolder: process.env.NUGET_PACKAGES || join(homedir(), ".nuget", "packages"),
    policy: JSON.parse(readFileSync(join(here, "licences.json"), "utf8")),
  });
  for (const problem of problems) console.error(process.env.GITHUB_ACTIONS ? `::error title=Dependency policy::${problem}` : problem);
  console.log(problems.length > 0
    ? `${problems.length} problem(s). The rules: docs/architecture/decisions/0061-dependency-policy.md`
    : `${packages} packages: exact versions, locked, licences allowed or recorded.`);
  process.exitCode = problems.length > 0 ? 1 : 0;
}
