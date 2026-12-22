import assert from 'node:assert/strict';
import test from 'node:test';
import { normalized, undocumented, untestedAlerts, vinetteMetrics } from './check-observability.mjs';

test('the Vinette metrics of a text are found once each, sorted', () => {
  const text = 'rate(vinette_mail_errors_total[5m]) + vinette_mail_errors_total + http_server_request_duration_seconds_count + vinette_webhooks_queued';
  assert.deepEqual(vinetteMetrics(text), ['vinette_mail_errors_total', 'vinette_webhooks_queued']);
});

test('a metric the documentation never names is reported', () => {
  const docs = '`vinette_mail_errors_total` and `vinette_external_call_duration_seconds`';
  assert.deepEqual(undocumented(['vinette_mail_errors_total', 'vinette_misspelt_total'], docs), ['vinette_misspelt_total']);
});

test('a histogram is documented by its base name', () => {
  const docs = '`vinette_external_call_duration_seconds`';
  assert.deepEqual(undocumented(['vinette_external_call_duration_seconds_bucket', 'vinette_external_call_duration_seconds_count'], docs), []);
});

test('an alert needs a test that it fires and one that it is silent', () => {
  const rules = '      - alert: Full\n      - alert: Half\n      - alert: None\n';
  const tests = '  - name: Full fires\n  - name: Full silent\n  - name: Half fires\n  - name: Half silent without traffic\n';
  assert.deepEqual(untestedAlerts(rules, tests), ['Half', 'None']);
});

test('line endings do not make two copies differ', () => {
  assert.equal(normalized('a\r\nb'), normalized('a\nb'));
});
