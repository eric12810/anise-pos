import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

const pos = readFileSync(new URL('../src/AnisePOS.Api/wwwroot/pos.html', import.meta.url), 'utf8');
const nav = readFileSync(new URL('../src/AnisePOS.Api/wwwroot/pos-navigation.js', import.meta.url), 'utf8');
const normalizer = nav.match(/  window\.aniseNormalizePosPhone = value => \{[\s\S]*?\n  \};/)?.[0];
const handover = pos.slice(pos.indexOf("window.addEventListener('anise-open-caller-order'"), pos.indexOf('    function updateEstimateOptions'));
const lookup = pos.slice(pos.indexOf('    async function lookupCustomer('), pos.indexOf("    document.querySelector('#customer-select').onchange"));
const display = pos.match(/    function displayCustomer\([^\n]+/)?.[0];
const input = pos.slice(pos.indexOf("document.querySelector('#customer-phone').addEventListener('input'"), pos.indexOf('function setPostcodeSearchValue'));
assert.ok(normalizer && handover && lookup && display && input);

function openCaller(phone, match, {draft = false, confirm = true} = {}) {
  const requests = [], scheduled = [], opened = [], appliedAddresses = [];
  const events = new Map();
  const elements = new Map();
  for (const id of ['customer-name', 'customer-phone', 'delivery-address', 'delivery-address-2',
    'notes', 'custom-fee-description', 'custom-fee', 'delivery-fee', 'phone-lookup-status',
    'customer-choice']) elements.set(id, {value: '', textContent: '', hidden: true});
  elements.get('custom-fee').value = '0';
  elements.get('delivery-fee').value = '0';
  elements.get('customer-phone').addEventListener = (_type, handler) => { elements.get('customer-phone').oninput = handler; };
  elements.get('customer-phone').dispatchEvent = event => elements.get('customer-phone').oninput(event);
  elements.get('customer-phone').scrollIntoView = () => {};
  elements.get('customer-phone').focus = () => {};
  const context = {
    window: {
      addEventListener: (type, handler) => events.set(type, handler),
      dispatchEvent: event => { if (event.type === 'anise-caller-order-opened') opened.push(event.detail.eventId); events.get(event.type)?.(event); },
      confirm: () => confirm,
    },
    document: {
      getElementById: id => elements.get(id),
      querySelector: selector => elements.get(selector.slice(1)),
    },
    Event: class { constructor(type) { this.type = type; this.target = elements.get('customer-phone'); } },
    CustomEvent: class { constructor(type, options) { this.type = type; this.detail = options.detail; } },
    state: {cart: draft ? [{}] : [], deliveryAddress: {postcode: ''}, type: 'Collection', payment: 'Cash'},
    placingOrder: false, printingDraft: false, savingAddress: false,
    phoneLookupTimer: null, phoneLookupVersion: 0, deliveryEditVersion: 0,
    selectedCustomerId: null, selectedCustomerName: '', selectedAddressId: null, savedAddresses: [],
    savedAddressToggle: {hidden: true}, savedSuggestions: {render: () => {}, open: () => {}},
    clearCurrentOrder: () => { throw new Error('Unexpected draft replacement'); },
    clearSavedSelection: () => {},
    applySavedAddress: address => appliedAddresses.push(address),
    splitSavedAddress: () => ({postcode: '', line1: '', line2: ''}),
    clearTimeout: () => {},
    setTimeout: (callback, delay) => { scheduled.push({callback, delay}); return scheduled.length; },
    fetch: async url => { requests.push(url); return {ok: true, json: async () => match}; },
    encodeURIComponent,
  };
  const script = `${normalizer}\n${display}\n${lookup}\n${input}\n${handover}\nwindow.dispatchEvent(new CustomEvent('anise-open-caller-order', {detail:{phone:${JSON.stringify(phone)}, eventId:'call-1'}}));`;
  runInNewContext(script, context);
  return {elements, requests, scheduled, opened, appliedAddresses, context};
}

test('Caller ID fills the phone textbox and looks up a new customer', async () => {
  const result = openCaller('+44 7123 456789', {});
  assert.equal(result.elements.get('customer-phone').value, '07123456789');
  assert.deepEqual(result.opened, ['call-1']);
  assert.equal(result.scheduled[0].delay, 500);
  await result.scheduled[0].callback();
  assert.deepEqual(result.requests, ['/api/orders/address-by-phone?phone=07123456789']);
  assert.equal(result.context.selectedCustomerId, null);
});

test('Caller ID uses the existing multi-address customer lookup', async () => {
  const addresses = [{addressId: 'home', line1: '1 High Street', postcode: 'SW1A 1AA'},
    {addressId: 'work', line1: '2 Market Street', postcode: 'SW1A 2BB'}];
  const result = openCaller('+44 20 7912-3456', {customerId: 'customer-1', customerName: 'Existing customer', addresses});
  assert.equal(result.elements.get('customer-phone').value, '02079123456');
  await result.scheduled[0].callback();
  assert.deepEqual(result.requests, ['/api/orders/address-by-phone?phone=02079123456']);
  assert.equal(result.context.selectedCustomerId, 'customer-1');
  assert.equal(result.context.savedAddresses.length, 2);
  assert.equal(result.appliedAddresses[0]?.addressId, 'home');
});

test('invalid caller and declined draft replacement leave the textbox unchanged', () => {
  const invalid = openCaller('Withheld', {});
  assert.equal(invalid.elements.get('customer-phone').value, '');
  assert.deepEqual(invalid.opened, []);
  const declined = openCaller('+447123456789', {}, {draft: true, confirm: false});
  assert.equal(declined.elements.get('customer-phone').value, '');
  assert.deepEqual(declined.opened, []);
});
