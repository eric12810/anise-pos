import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';

const web = path.resolve('src/AnisePOS.Api/wwwroot');
const read = name => fs.readFileSync(path.join(web, name), 'utf8');

test('every shared POS navigation has the same five links and role limits', () => {
  const pages = ['pos.html', 'orders.html', 'history.html', 'customers.html', 'website-settings.html', 'promotions.html', 'postcode-streets.html'];
  const expected = ['/pos.html', '/orders.html', '/history.html', '/customers.html', '/website-settings.html'];
  for (const page of pages) {
    const nav = read(page).match(/<nav class="pos-navigation"[^>]*>(.*?)<\/nav>/s)?.[1];
    assert.ok(nav, `${page} has shared navigation`);
    const links = [...nav.matchAll(/<a\s+([^>]+)>/g)].map(([, attributes]) => ({
      href: attributes.match(/href="([^"]+)"/)?.[1],
      roles: attributes.match(/data-roles="([^"]+)"/)?.[1],
    }));
    assert.deepEqual(links.map(link => link.href), expected, page);
    assert.equal(links[3].roles, 'Owner,Manager,Cashier', page);
    assert.equal(links[4].roles, 'Owner,Manager', page);
  }
});

test('POS loads categories and dishes without the removed Settings link ID', async () => {
  const html = read('pos.html');
  const start = html.indexOf('async function load(){');
  const end = html.indexOf('\n    function escapeMenuText', start);
  assert.ok(start > 0 && end > start);
  const requests = [];
  const staffLabel = {textContent: ''};
  const menu = [{id: 'category-1', products: [{id: 'dish-1'}]}];
  const state = {menu: [], category: null};
  let rendered = false;
  const context = {
    state,
    document: {querySelector: selector => selector === '#staff' ? staffLabel : null},
    fetch: async url => {
      requests.push(url);
      return {ok: true, json: async () => url === '/api/staff/me' ? {name: 'Test Staff', role: 'Owner'} : menu};
    },
    renderMenu: () => {rendered = true;},
  };
  vm.createContext(context);
  vm.runInContext(html.slice(start, end), context);
  await context.load();
  assert.deepEqual(requests, ['/api/staff/me', '/api/menu']);
  assert.equal(staffLabel.textContent, 'Test Staff · Owner');
  assert.equal(state.category, 'category-1');
  assert.deepEqual(state.menu, menu);
  assert.ok(rendered);
});

test('Settings selects the requested section, guards Staff, and follows browser history', () => {
  const html = read('website-settings.html');
  const start = html.indexOf('(function(){\n  const loadedScripts=');
  const end = html.indexOf('})();\n</script>', start);
  assert.ok(start > 0 && end > start);
  const code = html.slice(start, end + 5);
  const ids = ['delivery', 'ordering', 'promo-codes', 'promotions', 'printer', 'pos-settings', 'staff-management', 'reports', 'menu-manager'];
  const sections = ids.map(id => ({id, hidden: true}));
  const links = ids.map(id => ({href: `#${id}`, attrs: new Map(), getAttribute(name) {return name === 'href' ? this.href : this.attrs.get(name)}, setAttribute(name, value) {this.attrs.set(name, value)}, removeAttribute(name) {this.attrs.delete(name)}}));
  const events = new Map();
  const calls = [];
  const scripts = [];
  const location = {pathname: '/website-settings.html', search: '', hash: '#staff-management'};
  const window = {settingsRole: 'Manager', addEventListener: (name, listener) => events.set(name, listener), initDeliverySettings: () => calls.push('delivery'), initStaffSettings: () => calls.push('staff'), initReportsSettings: () => calls.push('reports')};
  const document = {querySelectorAll: selector => selector === '.settings-section' ? sections : links, createElement: () => ({}), head: {append: script => scripts.push(script)}, body: {classList: {toggle: (name, enabled) => calls.push(`${name}:${enabled}`)}}};
  const history = {replaceState: (state, title, url) => {location.hash = url.slice(url.indexOf('#')); calls.push('replace')}};
  vm.runInNewContext(code, {window, document, location, history});
  assert.equal(location.hash, '#delivery');
  assert.equal(sections.find(section => !section.hidden)?.id, 'delivery');
  assert.ok(!calls.includes('staff'));
  assert.equal(links.find(link => link.href === '#delivery').attrs.get('aria-current'), 'location');

  location.hash = '#reports';
  events.get('hashchange')();
  assert.equal(sections.find(section => !section.hidden)?.id, 'reports');
  assert.ok(calls.includes('reports'));
  assert.equal(links.find(link => link.href === '#reports').attrs.get('aria-current'), 'location');

  window.settingsRole = 'Owner';
  location.hash = '#staff-management';
  events.get('hashchange')();
  assert.equal(sections.find(section => !section.hidden)?.id, 'staff-management');
  assert.ok(calls.includes('staff'));

  location.hash = '#reports';
  events.get('hashchange')();
  assert.equal(sections.find(section => !section.hidden)?.id, 'reports');

  location.hash = '#menu-manager';
  events.get('hashchange')();
  assert.equal(sections.find(section => !section.hidden)?.id, 'menu-manager');
  assert.equal(scripts.length, 1);
  assert.equal(scripts[0].src, '/menu-settings.js?v=1');
  window.initMenuSettings = () => calls.push('menu');
  scripts[0].onload();
  assert.ok(calls.includes('menu'));
  events.get('hashchange')();
  assert.equal(scripts.length, 1, 'revisiting Menu manager does not load another script');
});

test('legacy links replace history and menu management is a Settings section', () => {
  assert.match(read('staff-admin.html'), /location\.replace\('\/website-settings\.html#staff-management'\)/);
  assert.match(read('reports.html'), /location\.replace\('\/website-settings\.html#reports'\)/);
  assert.match(read('website-settings.html'), /<a href="#menu-manager" data-roles="Owner,Manager" hidden>Menu manager<\/a>/);
  assert.match(read('website-settings.html'), /id="menu-manager" aria-labelledby="menu-manager-heading" hidden/);
  assert.match(read('menu-admin.html'), /location\.replace\('\/website-settings\.html#menu-manager'\)/);
  assert.match(read('end-of-day.html'), /href="\/website-settings\.html#reports">Back to reports/);
});
