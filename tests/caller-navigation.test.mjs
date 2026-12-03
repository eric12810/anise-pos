import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

const source = readFileSync(new URL('../src/AnisePOS.Api/wwwroot/caller-notifications.js', import.meta.url), 'utf8');
const navigation = readFileSync(new URL('../src/AnisePOS.Api/wwwroot/pos-navigation.js', import.meta.url), 'utf8');
const harness = readFileSync(new URL('./caller-navigation-harness.js', import.meta.url), 'utf8');
const normalizerSource = navigation.match(/  window\.aniseNormalizePosPhone = value => \{[\s\S]*?\n  \};/)?.[0];
assert.ok(normalizerSource, 'POS phone normalizer is present');

test('caller navigation lifecycle and order handoff', () => {
  const checks = runInNewContext(harness, { callerSource: source, normalizerSource });
  assert.equal(checks, 58);
});
