import assert from 'node:assert/strict';
import { test } from 'node:test';
import { looseComposeImages, notExecutableScripts, undigestedManifestImages, undigestedStandImages, unpinnedActions, unpinnedFroms } from './check-pins.mjs';

const sha = 'a'.repeat(40);

test('an action has to be a commit SHA', () => {
  const text = `steps:\n  - uses: actions/checkout@${sha} # v7\n  - uses: actions/cache@v4\n  - uses: ./local\n    uses: x/y@main\n`;
  assert.deepEqual(unpinnedActions(text), ['actions/cache@v4', 'x/y@main']);
});

test('a FROM needs a digest unless it is a stage of the same file', () => {
  const text = `FROM --platform=$BUILDPLATFORM node:24@sha256:abc AS a\nFROM node:24 AS b\nFROM a AS c\nFROM scratch\nfrom ubuntu:x`;
  assert.deepEqual(unpinnedFroms(text), ['node:24', 'ubuntu:x']);
});

test('a compose image needs an exact tag', () => {
  const text = `services:\n  a:\n    image: foo/bar:1.2.3\n  b:\n    image: foo/baz:latest\n  c:\n    image: foo/qux\n  d:\n    image: host:5000/x:2@sha256:abc\n`;
  assert.deepEqual(looseComposeImages(text), ['foo/baz:latest', 'foo/qux']);
});

test('an image of a CI manifest needs a digest', () => {
  const text = `containers:\n  - name: a\n    image: redis:7@sha256:abc\n  - name: b\n    image: redis:7\n`;
  assert.deepEqual(undigestedManifestImages(text), ['redis:7']);
});

test('a shell script of scripts/ needs mode 100755 in git', () => {
  const index = ['100755 aaa 0\tscripts/a.sh', '100644 bbb 0\tscripts/b.sh', '100644 ccc 0\tscripts/c.mjs', '100644 ddd 0\tscripts/sub/d.sh', ''].join('\n');
  assert.deepEqual(notExecutableScripts(index), ['scripts/b.sh']);
});

test('an image of the pentest stand needs a digest, the one the runner chooses does not', () => {
  const text = 'services:\n  a:\n    image: ${VINETTE_IMAGE:?run stand.sh}\n  b:\n    image: redis:8\n  c:\n    image: redis:8@sha256:abc\n';
  assert.deepEqual(undigestedStandImages(text), ['redis:8']);
});
