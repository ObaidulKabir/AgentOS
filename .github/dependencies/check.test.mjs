// Tests of the dependency check (ADR-0061). Run: node --test .github/dependencies/*.test.mjs

import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { describe, it } from "node:test";
import { fileURLToPath } from "node:url";
import { check, inexactVersions, isAllowed, licenceIn } from "./check.mjs";

const policy = JSON.parse(readFileSync(join(dirname(fileURLToPath(import.meta.url)), "licences.json"), "utf8"));
const expression = (name) => `<package><metadata><license type="expression">${name}</license></metadata></package>`;
const exception = { package: "Odd.Package", version: "1.0.0", licence: "MIT", reason: "Read by a person", approval: "The owner" };

/** A repository with one project that uses one package, Odd.Package 1.0.0, indirectly. */
function problemsWith({ nuspec = expression("MIT"), exceptions = [], locked = true, version = "1.0.0" } = {}) {
  const root = mkdtempSync(join(tmpdir(), "dependency-check-"));
  const write = (path, text) => {
    mkdirSync(dirname(join(root, path)), { recursive: true });
    writeFileSync(join(root, path), text);
  };
  try {
    write("Directory.Packages.props", `<PackageVersion Include="Parent" Version="${version}" />`);
    write("src/App/App.csproj", "<Project />");
    if (locked) {
      write("src/App/packages.lock.json", JSON.stringify({
        version: 2,
        dependencies: {
          "net10.0": { "Odd.Package": { type: "Transitive", resolved: "1.0.0" }, "agentos.kernel": { type: "Project" } },
          "net10.0/linux-x64": {},
        },
      }));
    }
    if (nuspec) write("packages/odd.package/1.0.0/odd.package.nuspec", nuspec);
    return check({ root, packageFolder: join(root, "packages"), policy: { ...policy, exceptions } }).problems;
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

describe("the licence rule", () => {
  it("allows exactly the licences ADR-0061 names", () => {
    assert.deepEqual(policy.allowed, ["MIT", "Apache-2.0", "BSD-2-Clause", "BSD-3-Clause", "ISC", "PostgreSQL"]);
  });

  it("reads combined licences: one side of OR is enough, AND needs both", () => {
    for (const ok of ["MIT", "GPL-3.0-only OR MIT", "MIT AND ISC", "(GPL-3.0-only OR MIT) AND Apache-2.0"])
      assert.equal(isAllowed(ok, policy.allowed), true, ok);
    for (const no of ["GPL-3.0-only", "MIT AND GPL-3.0-only", "MIT WITH Some-exception", "MIT ISC", "(MIT", "mit-like", ""])
      assert.equal(isAllowed(no, policy.allowed), false, no);
  });

  it("does not trust a licence file, a link or a commented-out licence", () => {
    assert.match(licenceIn('<license type="file">LICENSE.txt</license>').unclear, /licence file/);
    assert.match(licenceIn("<licenseUrl>https://example.com/l</licenseUrl>").unclear, /link/);
    assert.match(licenceIn(`<!-- ${expression("MIT")} -->`).unclear, /no licence/);
  });
});

describe("the check of a repository", () => {
  it("passes an allowed licence", () => assert.deepEqual(problemsWith(), []));

  it("fails an indirect package whose licence is neither allowed nor recorded", () => {
    const problems = problemsWith({ nuspec: expression("GPL-3.0-only") });
    assert.equal(problems.length, 1);
    assert.match(problems[0], /odd\.package\/1\.0\.0 \(src\/App\/App\.csproj\): licence GPL-3\.0-only is not allowed/);
  });

  it("passes it once an exception for that version is recorded", () =>
    assert.deepEqual(problemsWith({ nuspec: expression("GPL-3.0-only"), exceptions: [exception] }), []));

  it("fails an exception for another version, or without an approval", () => {
    const other = problemsWith({ nuspec: expression("GPL-3.0-only"), exceptions: [{ ...exception, version: "2.0.0" }] });
    assert.equal(other.length, 2);
    const unapproved = problemsWith({ nuspec: expression("GPL-3.0-only"), exceptions: [{ ...exception, approval: " " }] });
    assert.match(unapproved[0], /missing approval/);
    assert.equal(unapproved.length, 2);
  });

  it("fails a project without a lock file", () => assert.match(problemsWith({ locked: false })[0], /no packages\.lock\.json/));

  it("fails a package it cannot read", () => assert.match(problemsWith({ nuspec: null })[0], /not on this machine/));

  it("fails a version that is not exact", () => {
    assert.match(problemsWith({ version: "[1.0.0, 2.0.0)" })[0], /Parent: give one exact version/);
    assert.deepEqual(inexactVersions('<PackageVersion Include="A" Version="1.*" /><PackageVersion Include="B" />'), ["A", "B"]);
    assert.deepEqual(inexactVersions('<PackageVersion Include="A" Version="1.2.3-beta.1" />'), []);
  });
});
