// Pins (VIN-281): what the build takes from outside is pinned, so that a changed upstream cannot change what we build or what we run.
//   - every `uses:` in .github/workflows is a commit SHA of 40 hex digits (a tag can be moved); local `./` actions are fine;
//   - every external `FROM` in a Dockerfile carries `@sha256:` (a stage of the same file does not);
//   - the images of the development compose files have an exact version tag, not `latest` or no tag;
//   - the images of the Kubernetes manifests for the CI of the Helm chart (deploy/helm/ci) carry `@sha256:`;
//   - the images of the stand for a penetration test (deploy/pentest) carry `@sha256:`;
//   - every shell script in scripts/ has the executable bit in git (mode 100755): the workflows and the documents run them directly, and a 100644 script fails with "Permission denied" (exit 126) on Linux.
// Dependabot (.github/dependabot.yml) moves the pins forward. The pure functions are tested in check-pins.test.mjs.
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export function unpinnedActions(text) {
  const bad = [];
  for (const [, ref] of text.matchAll(/^\s*-?\s*uses:\s*(\S+)/gm)) {
    if (ref.startsWith('./')) continue;
    if (!/@[0-9a-f]{40}$/.test(ref)) bad.push(ref);
  }
  return bad;
}

export function unpinnedFroms(text) {
  const stages = new Set();
  const bad = [];
  for (const line of text.split(/\r?\n/)) {
    const m = /^\s*FROM\s+(?:--\S+\s+)*(\S+)(?:\s+AS\s+(\S+))?/i.exec(line);
    if (!m) continue;
    const [, image, stage] = m;
    if (!stages.has(image) && image !== 'scratch' && !image.includes('@sha256:')) bad.push(image);
    if (stage) stages.add(stage);
  }
  return bad;
}

export function looseComposeImages(text) {
  const bad = [];
  for (const [, image] of text.matchAll(/^\s*image:\s*(\S+)/gm)) {
    const tag = /:([^:/@]+)(@sha256:\w+)?$/.exec(image)?.[1];
    if (!tag || tag === 'latest') bad.push(image);
  }
  return bad;
}

export function undigestedManifestImages(text) {
  const bad = [];
  for (const [, image] of text.matchAll(/^\s*-?\s*image:\s*(\S+)/gm)) {
    if (!image.includes('@sha256:')) bad.push(image);
  }
  return bad;
}

// The compose file of a stand that others run (deploy/pentest): every external image carries `@sha256:`; `${...}` is chosen by the person who runs it.
export function undigestedStandImages(text) {
  return undigestedManifestImages(text).filter((image) => !image.startsWith('${'));
}

// `gitIndex` is the output of `git ls-files -s scripts`: "<mode> <object> <stage>\t<path>" per line.
export function notExecutableScripts(gitIndex) {
  const bad = [];
  for (const line of gitIndex.split(/\r?\n/)) {
    const m = /^(\d{6}) \S+ \d\t(scripts\/[^/]+\.sh)$/.exec(line.trim());
    if (m && m[1] !== '100755') bad.push(m[2]);
  }
  return bad;
}

function main() {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
  const problems = [];
  const workflows = join(root, '.github', 'workflows');
  for (const file of existsSync(workflows) ? readdirSync(workflows).filter((f) => /\.ya?ml$/.test(f)) : []) {
    for (const ref of unpinnedActions(readFileSync(join(workflows, file), 'utf8'))) problems.push(`.github/workflows/${file}: ${ref} is not pinned to a commit SHA`);
  }
  const docker = join(root, 'deploy', 'docker');
  for (const file of readdirSync(docker)) {
    if (/^Dockerfile/.test(file)) {
      for (const image of unpinnedFroms(readFileSync(join(docker, file), 'utf8'))) problems.push(`deploy/docker/${file}: FROM ${image} has no @sha256 digest`);
    }
    if (/^compose.*\.ya?ml$/.test(file) && file !== 'compose.yaml') {
      for (const image of looseComposeImages(readFileSync(join(docker, file), 'utf8'))) problems.push(`deploy/docker/${file}: ${image} has no exact version tag`);
    }
  }
  const manifests = join(root, 'deploy', 'helm', 'ci');
  for (const file of existsSync(manifests) ? readdirSync(manifests).filter((f) => /\.ya?ml$/.test(f)) : []) {
    for (const image of undigestedManifestImages(readFileSync(join(manifests, file), 'utf8'))) problems.push(`deploy/helm/ci/${file}: ${image} has no @sha256 digest`);
  }
  const stand = join(root, 'deploy', 'pentest', 'compose.yaml');
  for (const image of undigestedStandImages(readFileSync(stand, 'utf8'))) problems.push(`deploy/pentest/compose.yaml: ${image} has no @sha256 digest`);
  try {
    const index = execFileSync('git', ['ls-files', '-s', 'scripts'], { cwd: root, encoding: 'utf8' });
    for (const file of notExecutableScripts(index)) problems.push(`${file}: no executable bit in git (run: git update-index --chmod=+x ${file})`);
  } catch {
    // not a git checkout (an exported archive): nothing to check
  }
  for (const problem of problems) console.error(`pins: ${problem}`);
  if (problems.length > 0) process.exit(1);
  console.log('All actions, base images and development images are pinned.');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
