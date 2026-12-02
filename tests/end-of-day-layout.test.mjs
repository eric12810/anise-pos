import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const html = fs.readFileSync(new URL('../src/AnisePOS.Api/wwwroot/end-of-day.html', import.meta.url), 'utf8');
const start = html.indexOf('function endOfDayLines(');
const end = html.indexOf('function endOfDayEpsonContent(', start);
const context = vm.createContext({});
vm.runInContext(html.slice(start, end), context);

test('receipt has the requested order, excludes POS Card, and counts manual Stripe once', () => {
  const lines = context.endOfDayLines(
    {websiteCard: 21, websiteCash: 13, sumUp: 17, posCash: 19, posCard: 23, recordedPosStripe: 29},
    {justEatCard: 1, justEatCash: 2, uberEats: 3, deliveroo: 4, externalStripe: 5});
  assert.deepEqual(Array.from(lines.individual, ([name]) => name), [
    'Just Eat Card', 'Just Eat Cash', 'Uber Eats', 'Deliveroo',
    'Website Card', 'Website Cash', 'SumUp', 'POS Cash', 'Stripe']);
  assert.deepEqual(Array.from(lines.summary, ([name, amount]) => [name, amount]),
    [['Total', 85], ['Cash', 34]]);
  assert.equal(lines.individual[8][1], 5);
  assert.match(html, /visibleSummary\.forEach\(\(\[label,value\]\)=>\{row\(label,value,true\);separator\(\)\}/);
});

test('zero balances are omitted from the preview and receipt', () => {
  const lines = context.endOfDayLines(
    {websiteCard: 0, websiteCash: 0, sumUp: 0, posCash: 0, posCard: 0, recordedPosStripe: 0},
    {justEatCard: 0, justEatCash: 0, uberEats: 0, deliveroo: 0, externalStripe: 0});
  assert.equal(lines.individual.length, 9);
  assert.equal(lines.individual.every(([, amount]) => amount === 0), true);
  assert.deepEqual(Array.from(lines.summary, ([, amount]) => amount), [0, 0]);
  assert.match(html, /if\(!nonZero\(value\)\)return/);
  assert.match(html, /return nonZero\(value\)\?/);
  assert.match(html, /lines\.summary\.filter\(\(\[,value\]\)=>nonZero\(value\)\)/);
});
