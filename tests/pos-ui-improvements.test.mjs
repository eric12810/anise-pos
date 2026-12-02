import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const pos = fs.readFileSync(path.join(root, 'src/AnisePOS.Api/wwwroot/pos.html'), 'utf8');
const queue = fs.readFileSync(path.join(root, 'src/AnisePOS.Api/wwwroot/orders.js'), 'utf8');

function extract(source, start, end) {
  const first = source.indexOf(start);
  const last = source.indexOf(end, first);
  assert.ok(first >= 0 && last > first);
  return source.slice(first, last);
}

test('Rice and Noodles select the large available size and retain its basket price', () => {
  const rice = {id: 'rice', name: 'Smoky Chicken Fried Rice', variants: [{id: 'small', name: '500ml', price: 6}, {id: 'large', name: '750ml', price: 7.5}]};
  const duckRice = {id: 'duck-rice', name: 'Crispy Duck Fried Rice', variants: [{id: 'duck-small', name: '500ml', price: 7}, {id: 'duck-large', name: '750ml', price: 8.5}]};
  const noodles = {id: 'noodles', name: 'Singapore Rice Noodles', variants: [{id: 'small', name: 'Small', price: 6}, {id: 'large', name: 'Large', price: 8}]};
  const curry = {id: 'curry', name: 'Vegan Sauces', variants: [{id: 'small', name: 'Small', price: 6}, {id: 'large', name: 'Large', price: 8}]};
  const veganNoodles = ['Singapore Rice Noodles', 'Vegetable Rice Noodles'].map((name, index) => ({id: 'vegan-noodles-' + index, name, variants: [{id: 'vegan-small-' + index, name: '500ml', price: 6}, {id: 'vegan-large-' + index, name: '750ml', price: 7.5}]}));
  const veganRice = {id: 'vegan-rice', name: 'Fried Rice', variants: [{id: 'fried-small', name: '500ml', price: 5.5}, {id: 'fried-large', name: '750ml', price: 7}]};
  const state = {menu: [{id: 'rice-category', name: 'Rice', products: [rice, duckRice]}, {id: 'noodles-category', name: 'Noodles', products: [noodles]}, {id: 'curry-category', name: 'Curry', products: [curry]}, {id: 'creations-category', name: 'Anise Creations', products: [rice, duckRice, curry]}, {id: 'vegan-category', name: 'Vegan Sides', products: [rice, ...veganNoodles, veganRice, curry]}], category: 'rice-category', cart: []};
  const context = vm.createContext({state, renderCart() {}});
  vm.runInContext(extract(pos, '    function largeRiceOrNoodleVariant(product)', '    function renderMenu()') +
    extract(pos, '    function cartLineKey(', '    function requiresSelection('), context);
  assert.equal(vm.runInContext('defaultVariant(state.menu[0].products[0]).id', context), 'large');
  state.category = 'noodles-category';
  assert.equal(vm.runInContext('defaultVariant(state.menu[1].products[0]).id', context), 'large');
  state.category = 'curry-category';
  assert.equal(vm.runInContext('defaultVariant(state.menu[2].products[0]).id', context), 'small');
  state.category = 'creations-category';
  assert.equal(vm.runInContext('defaultVariant(state.menu[3].products[0]).id', context), 'large');
  assert.equal(vm.runInContext('defaultVariant(state.menu[3].products[1]).id', context), 'duck-large');
  assert.equal(vm.runInContext('defaultVariant(state.menu[3].products[2]).id', context), 'small');
  state.category = 'vegan-category';
  assert.equal(vm.runInContext('defaultVariant(state.menu[4].products[0]).id', context), 'large');
  assert.equal(vm.runInContext('defaultVariant(state.menu[4].products[1]).id', context), 'vegan-large-0');
  assert.equal(vm.runInContext('defaultVariant(state.menu[4].products[2]).id', context), 'vegan-large-1');
  assert.equal(vm.runInContext('defaultVariant(state.menu[4].products[3]).id', context), 'fried-large');
  assert.equal(vm.runInContext('defaultVariant(state.menu[4].products[4]).id', context), 'small');
  vm.runInContext('addToCart(state.menu[0].products[0], defaultVariant(state.menu[0].products[0]), [])', context);
  assert.equal(state.cart[0].variantId, 'large');
  assert.equal(state.cart[0].unit, 7.5);
  vm.runInContext('addToCart(state.menu[0].products[0], state.menu[0].products[0].variants[0], [])', context);
  assert.equal(state.cart[1].unit, 6);
});

test('Total opens Stripe for Stripe delivery and still copies the amount', async () => {
  const state = {type: 'Delivery', payment: 'Stripe'};
  const total = {textContent: '£18.50'};
  const status = {textContent: ''};
  const opened = [];
  const copied = [];
  const button = {};
  const document = {querySelector: selector => ({'#copy-total': button, '#total': total, '#copy-status': status})[selector]};
  const context = vm.createContext({state, document, location: {hostname: 'pos-staging.loveanise.co.uk'},
    window: {open: (...args) => {opened.push(args); return {}; }},
    navigator: {clipboard: {writeText: async value => {copied.push(value); }}}});
  vm.runInContext(extract(pos, "    document.querySelector('#copy-total').onclick = async () => {", "    document.querySelectorAll('#types button')"), context);
  await button.onclick();
  assert.equal(copied[0], '18.50');
  assert.equal(opened.length, 1);
  assert.match(opened[0][0], /\/test\/payments\/new$/);
  assert.match(status.textContent, /Stripe opened/);
  state.payment = 'SumUp';
  await button.onclick();
  assert.equal(opened.length, 1);
  state.payment = 'Stripe'; state.type = 'Collection';
  await button.onclick();
  assert.equal(opened.length, 1);
});

class Element {
  constructor(tag, text, className) {
    this.tag = tag; this.textContent = text || ''; this.className = className || '';
    this.children = []; this.listeners = {}; this.attrs = {}; this.classList = {add() {}, toggle() {}};
  }
  append(...nodes) { this.children.push(...nodes); }
  addEventListener(name, callback) { this.listeners[name] = callback; }
  setAttribute(name, value) { this.attrs[name] = value; }
}
function all(node) { return [node, ...node.children.flatMap(all)]; }

test('WEB card shows contact details; unpaid POS delivery can start and still shows Mark paid', () => {
  const context = vm.createContext({
    element: (tag, text, className) => new Element(tag, text, className),
    money: {format: amount => `£${amount.toFixed(2)}`},
    createPaymentDropdown: () => ({toggle() {}}),
    markPaid() {}, startDelivery() {}, advance() {}, cancelOrder() {},
  });
  vm.runInContext(extract(queue, 'function deliveryPostcode(', 'function loadQueueMaps(') +
    extract(queue, 'function buildOrderCard(', 'async function cancelOrder('), context);
  const base = {orderNumber: 1024, orderType: 'Delivery', status: 'Ready', createdAtUtc: '2026-12-02T12:00:00Z',
    customerPhone: '07123456789', deliveryAddress: 'NW1 8ET\n10 High Street\nLondon', total: 20,
    paymentMethod: 'Cash', paymentStatus: 'Pending', lines: [], notes: null};
  const web = vm.runInContext('buildOrderCard(order, "ready", true)', vm.createContext({...context, order: {...base, source: 'WEB', paymentProvider: 'WebsiteCash'}}));
  const webNodes = all(web);
  assert.equal(webNodes.find(node => node.tag === 'h3').textContent, '#1024 · WEB · DELIVERY');
  assert.ok(webNodes.some(node => node.textContent === base.deliveryAddress));
  assert.ok(webNodes.some(node => node.textContent === base.customerPhone));
  assert.equal(webNodes.find(node => node.textContent === 'Start delivery').disabled, true);

  const posOrder = {...base, source: 'POS', paymentProvider: null, orderNumber: 1025};
  const posCard = vm.runInContext('buildOrderCard(order, "ready", true)', vm.createContext({...context, order: posOrder}));
  const posNodes = all(posCard);
  assert.equal(posNodes.find(node => node.tag === 'h3').textContent, '#1025 · POS · DELIVERY');
  assert.notEqual(posNodes.find(node => node.textContent === 'Start delivery').disabled, true);
  assert.ok(posNodes.some(node => node.textContent === 'Mark paid'));
  assert.equal(posNodes.find(node => node.textContent === 'Mark completed').disabled, true);
});

test('website acceptance requires a delivery or collection time and keeps details read only', () => {
  const selected = [];
  const mapped = [];
  const context = vm.createContext({
    element: (tag, text, className) => new Element(tag, text, className),
    money: {format: amount => `£${amount.toFixed(2)}`},
    createPaymentDropdown: () => ({toggle() {}}),
    acceptWebsiteOrder: (_order, minutes) => selected.push(minutes),
    openDeliveryMap: (order, button) => mapped.push([order.orderNumber, button]),
    declineWebsiteOrder() {}, openAcceptance() {}, markPaid() {}, cancelOrder() {},
  });
  vm.runInContext(extract(queue, 'function deliveryPostcode(', 'function loadQueueMaps(') +
    extract(queue, 'function buildOrderCard(', 'async function cancelOrder('), context);
  for (const [type, quick, firstLong, step] of [
    ['Delivery', [30, 45, 60], 70, 10], ['Collection', [15, 20, 30], 35, 5]
  ]) {
    const order = {orderNumber: 1024, orderType: type, status: 'Placed', source: 'WEB',
      createdAtUtc: '2026-12-02T12:00:00Z', customerName: 'Customer', customerPhone: '07123456789',
      paymentProvider: 'WebsiteCash', paymentMethod: 'Cash', paymentStatus: 'Pending',
      total: 20, lines: [{quantity: 1, productName: 'Dish', variantName: 'Regular', modifiers: [], notes: null}]};
    const card = vm.runInContext('buildOrderCard(order, "new", false, true)', vm.createContext({...context, order}));
    const nodes = all(card);
    assert.ok(nodes.some(node => node.textContent === `Estimated ${type} Time`));
    assert.ok(nodes.some(node => node.textContent === 'Customer'));
    assert.ok(nodes.some(node => node.textContent === 'Order total £20.00'));
    assert.ok(nodes.some(node => node.textContent === 'Cash · Pending'));
    assert.ok(nodes.some(node => node.textContent === 'Decline order'));
    assert.ok(!nodes.some(node => node.textContent === 'Cancel order' || node.textContent === 'Accept order'));
    const viewMap = nodes.find(node => node.textContent === 'View Map');
    if (type === 'Delivery') {
      assert.equal(viewMap.className, 'accept-map-button');
      assert.equal(viewMap.attrs['aria-label'], 'View delivery map for order 1024');
      assert.equal(nodes.find(node => node.className === 'accept-order-heading').children[1], viewMap);
      viewMap.listeners.click();
      assert.deepEqual(mapped.at(-1), [1024, viewMap]);
    } else assert.equal(viewMap, undefined);
    const buttons = nodes.filter(node => node.className === 'accept-time-choice');
    assert.deepEqual(buttons.map(node => node.textContent), quick.map(minutes => `${minutes} min`));
    buttons[0].listeners.click();
    assert.equal(selected.at(-1), quick[0]);
    const select = nodes.find(node => node.className === 'eta-wheel');
    assert.equal(select.children[0].value, '');
    assert.equal(select.children[0].selected, true);
    assert.equal(Number(select.children[1].value), firstLong);
    assert.equal(Number(select.children[2].value), firstLong + step);
    select.value = String(firstLong);
    select.listeners.change();
    assert.equal(selected.at(-1), firstLong);
  }
});
