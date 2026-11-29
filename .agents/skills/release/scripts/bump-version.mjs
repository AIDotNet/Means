#!/usr/bin/env node

import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const VERSION_REGEX = /^(\d+)\.(\d+)\.(\d{4})$/;

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const repoRoot = path.resolve(__dirname, "../../../..");

function usage() {
  console.error(
    [
      "Usage:",
      "  node .agents/skills/release/scripts/bump-version.mjs <x.x.xxxx>",
      "  node .agents/skills/release/scripts/bump-version.mjs --check <x.x.xxxx>",
    ].join("\n")
  );
  process.exit(1);
}

function parseArgs(argv) {
  let checkOnly = false;
  let version = null;

  for (const arg of argv) {
    if (arg === "--check") {
      checkOnly = true;
    } else if (arg === "-h" || arg === "--help") {
      usage();
    } else if (!version) {
      version = arg;
    } else {
      usage();
    }
  }

  if (!version) {
    usage();
  }

  const match = VERSION_REGEX.exec(version);
  if (!match) {
    console.error(
      `Invalid version "${version}". Expected format x.x.xxxx (regex: ^\\d+\\.\\d+\\.\\d{4}$), e.g. 1.0.0000.`
    );
    process.exit(1);
  }

  const [, major, minor, patchPadded] = match;
  const nugetVersion = `${major}.${minor}.${Number.parseInt(patchPadded, 10)}`;

  return { checkOnly, version, nugetVersion };
}

function readFile(relPath) {
  const fullPath = path.join(repoRoot, relPath);
  return fs.readFileSync(fullPath, "utf8");
}

function writeFile(relPath, content) {
  const fullPath = path.join(repoRoot, relPath);
  fs.writeFileSync(fullPath, content, "utf8");
}

function detectLineEnding(text) {
  return text.includes("\r\n") ? "\r\n" : "\n";
}

function updateXmlVersionPrefix(relPath, targetVersion, checkOnly, mismatches, updated) {
  const content = readFile(relPath);
  const regex = /(<VersionPrefix>)([^<]+)(<\/VersionPrefix>)/;
  const match = regex.exec(content);
  if (!match) {
    mismatches.push(`${relPath}: missing <VersionPrefix> element`);
    return;
  }

  if (match[2] === targetVersion) {
    return;
  }

  if (checkOnly) {
    mismatches.push(`${relPath}: expected <VersionPrefix>${targetVersion}</VersionPrefix>, found "${match[2]}"`);
    return;
  }

  const next = content.replace(regex, `$1${targetVersion}$3`);
  writeFile(relPath, next);
  updated.push(`${relPath}: ${match[2]} -> ${targetVersion}`);
}

function updateCsharpReadme(relPath, nugetVersion, checkOnly, mismatches, updated) {
  const content = readFile(relPath);
  const nupkgRegex = /Means\.Client\.\d+\.\d+\.\d+\.nupkg/g;
  const snupkgRegex = /Means\.Client\.\d+\.\d+\.\d+\.snupkg/g;

  const expectedNupkg = `Means.Client.${nugetVersion}.nupkg`;
  const expectedSnupkg = `Means.Client.${nugetVersion}.snupkg`;

  if (!nupkgRegex.test(content) || !snupkgRegex.test(content)) {
    mismatches.push(`${relPath}: missing Means.Client.<ver>.nupkg/.snupkg example`);
    return;
  }

  const next = content
    .replace(nupkgRegex, expectedNupkg)
    .replace(snupkgRegex, expectedSnupkg);

  if (next === content) {
    return;
  }

  if (checkOnly) {
    mismatches.push(`${relPath}: expected ${expectedNupkg} / ${expectedSnupkg}`);
    return;
  }

  writeFile(relPath, next);
  updated.push(`${relPath}: updated package examples to ${expectedNupkg} / ${expectedSnupkg}`);
}

function getByPath(obj, pathSegments) {
  let cur = obj;
  for (const key of pathSegments) {
    if (cur == null || typeof cur !== "object" || !(key in cur)) {
      return undefined;
    }
    cur = cur[key];
  }
  return cur;
}

function setByPath(obj, pathSegments, value) {
  let cur = obj;
  for (let i = 0; i < pathSegments.length - 1; i++) {
    cur = cur[pathSegments[i]];
  }
  cur[pathSegments[pathSegments.length - 1]] = value;
}

function updateJsonFields(relPath, fieldPaths, targetVersion, checkOnly, mismatches, updated) {
  const raw = readFile(relPath);
  const eol = detectLineEnding(raw);
  const trailingNewline = raw.endsWith("\n");
  const json = JSON.parse(raw);

  let changed = false;
  const changes = [];

  for (const segments of fieldPaths) {
    const current = getByPath(json, segments);
    const label = segments.join(".");
    if (current === undefined) {
      mismatches.push(`${relPath}: missing JSON path "${label}"`);
      continue;
    }
    if (current !== targetVersion) {
      if (checkOnly) {
        mismatches.push(`${relPath} (${label}): expected "${targetVersion}", found "${current}"`);
      } else {
        setByPath(json, segments, targetVersion);
        changed = true;
        changes.push(`${label}: ${current} -> ${targetVersion}`);
      }
    }
  }

  if (!checkOnly && changed) {
    let serialized = JSON.stringify(json, null, 2);
    if (eol === "\r\n") {
      serialized = serialized.replace(/\n/g, "\r\n");
    }
    if (trailingNewline) {
      serialized += eol;
    }
    writeFile(relPath, serialized);
    updated.push(`${relPath}: ${changes.join(", ")}`);
  }
}

function main() {
  const { checkOnly, version, nugetVersion } = parseArgs(process.argv.slice(2));
  const mismatches = [];
  const updated = [];

  updateXmlVersionPrefix("Directory.Build.props", version, checkOnly, mismatches, updated);
  updateXmlVersionPrefix("SDKs/csharp/Means.Client.csproj", version, checkOnly, mismatches, updated);
  updateCsharpReadme("SDKs/csharp/README.md", nugetVersion, checkOnly, mismatches, updated);

  updateJsonFields("SDKs/typescript/package.json", [["version"]], version, checkOnly, mismatches, updated);
  updateJsonFields(
    "SDKs/typescript/packages/sdk/package.json",
    [["version"]],
    version,
    checkOnly,
    mismatches,
    updated
  );
  updateJsonFields(
    "SDKs/typescript/packages/sdk-node/package.json",
    [["version"], ["dependencies", "@means/sdk"]],
    version,
    checkOnly,
    mismatches,
    updated
  );
  updateJsonFields(
    "SDKs/typescript/package-lock.json",
    [
      ["version"],
      ["packages", "", "version"],
      ["packages", "packages/sdk", "version"],
      ["packages", "packages/sdk-node", "version"],
      ["packages", "packages/sdk-node", "dependencies", "@means/sdk"],
    ],
    version,
    checkOnly,
    mismatches,
    updated
  );
  updateJsonFields(
    "SDKs/examples/typescript/package-lock.json",
    [
      ["packages", "../../typescript/packages/sdk", "version"],
      ["packages", "../../typescript/packages/sdk-node", "version"],
      ["packages", "../../typescript/packages/sdk-node", "dependencies", "@means/sdk"],
    ],
    version,
    checkOnly,
    mismatches,
    updated
  );
  updateJsonFields("web/package.json", [["version"]], version, checkOnly, mismatches, updated);
  updateJsonFields(
    "web/package-lock.json",
    [["version"], ["packages", "", "version"]],
    version,
    checkOnly,
    mismatches,
    updated
  );
  updateJsonFields("docs-site/package.json", [["version"]], version, checkOnly, mismatches, updated);
  updateJsonFields(
    "docs-site/package-lock.json",
    [["version"], ["packages", "", "version"]],
    version,
    checkOnly,
    mismatches,
    updated
  );

  if (mismatches.length > 0) {
    console.error(`Version check failed for ${version}:`);
    for (const item of mismatches) {
      console.error(`  - ${item}`);
    }
    process.exit(1);
  }

  if (checkOnly) {
    console.log(`All version files are synced to ${version} (NuGet package version: ${nugetVersion}).`);
    return;
  }

  if (updated.length === 0) {
    console.log(`All version files are already at ${version} (NuGet package version: ${nugetVersion}).`);
    return;
  }

  console.log(`Updated version to ${version} (NuGet package version: ${nugetVersion}):`);
  for (const item of updated) {
    console.log(`  - ${item}`);
  }
}

main();
