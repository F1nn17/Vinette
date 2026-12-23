import assert from 'node:assert/strict';
import { test } from 'node:test';
import { isCut, MANUAL, openMilestones, unreleasedEntries, securityTxtProblems } from './release-checklist.mjs';

test('a milestone with fewer closed tasks than counted is open', () => {
  const roadmap = '| M1 Начало | VIN-001 … VIN-003 | 3 из 3 |\n| M2 Дальше | VIN-004 … VIN-006 | 1 из 3 |\n';
  assert.deepEqual(openMilestones(roadmap), ['M2 Дальше: 1 из 3']);
});

test('closed milestones give no open ones', () => {
  assert.deepEqual(openMilestones('| M1 Начало | VIN-001 | 1 из 1 |\n'), []);
});

test('the entries of [Unreleased] stop at the next version', () => {
  const log = '# Changelog\n\n## [Unreleased]\n\n### Added\n- One.\n- Two.\n\n## [0.2.0] - 2026-12-17\n\n### Added\n- Old.\n';
  assert.deepEqual(unreleasedEntries(log), ['- One.', '- Two.']);
});

test('an empty [Unreleased] has no entries, and no section too', () => {
  assert.deepEqual(unreleasedEntries('## [Unreleased]\n\n## [0.2.0] - x\n- Old.\n'), []);
  assert.deepEqual(unreleasedEntries('## [0.2.0] - x\n- Old.\n'), []);
});

test('the manual list is not empty and names the documents it relies on', () => {
  assert.ok(MANUAL.length >= 5);
  assert.ok(MANUAL.some((item) => item.includes('docs/disaster-recovery.md')));
});

test('security.txt needs a contact and an end that is neither near nor too far', () => {
  const now = new Date('2026-12-22T00:00:00Z');
  const text = (expires) => `Contact: https://example.org/report\nExpires: ${expires}\n`;
  assert.deepEqual(securityTxtProblems(text('2027-12-01T00:00:00Z'), now), []);
  assert.equal(securityTxtProblems(text('2027-01-01T00:00:00Z'), now).length, 1);
  assert.equal(securityTxtProblems(text('2029-01-01T00:00:00Z'), now).length, 1);
  assert.equal(securityTxtProblems('# nothing', now).length, 2);
});

test('a version counts as cut only with its own dated section', () => {
  const cut = '## [Unreleased]\n\n## [1.0.0] - 2026-12-23\n- One.\n';
  assert.equal(isCut(cut, '1.0.0'), true);
  assert.equal(isCut(cut, '1.0.1'), false);
});
