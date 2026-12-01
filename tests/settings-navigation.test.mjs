import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';

const web = path.resolve('src/AnisePOS.Api/wwwroot');
const read = name => fs.readFileSync(path.join(web, name), 'utf8');

test('every shared POS navigation has the same five links and role limits', () => {
  const pages = ['pos.html', 'orders.html', 'history.html', 'customers.html', 'website-settings.html', 'menu-admin.html', 'promotions.html', 'postcode-streets.html'];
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

test('Settings selects the requested section, guards Staff, and follows browser history', () => {
  const html = read('website-settings.html');
  const start = html.indexOf('(function(){\n  const loadedScripts=');
  const end = html.indexOf('})();\n</script>', start);
  assert.ok(start > 0 && end > start);
  const code = html.slice(start, end + 5);
  const ids = ['delivery', 'ordering', 'promo-codes', 'promotions', 'printer', 'pos-settings', 'staff-management', 'reports'];
  const sections = ids.map(id => ({id, hidden: true}));
  const links = ids.map(id => ({href: `#${id}`, attrs: new Map(), getAttribute(name) {return name === 'href' ? this.href : this.attrs.get(name)}, setAttribute(name, value) {this.attrs.set(name, value)}, removeAttribute(name) {this.attrs.delete(name)}}));
  const events = new Map();
  const calls = [];
  const location = {pathname: '/website-settings.html', search: '', hash: '#staff-management'};
  const window = {settingsRole: 'Manager', addEventListener: (name, listener) => events.set(name, listener), initDeliverySettings: () => calls.push('delivery'), initStaffSettings: () => calls.push('staff'), initReportsSettings: () => calls.push('reports')};
  const document = {querySelectorAll: selector => selector === '.settings-section' ? sections : links, body: {classList: {toggle: (name, enabled) => calls.push(`${name}:${enabled}`)}}};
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
});

test('legacy links replace history and menu management remains a Settings subpage', () => {
  assert.match(read('staff-admin.html'), /location\.replace\('\/website-settings\.html#staff-management'\)/);
  assert.match(read('reports.html'), /location\.replace\('\/website-settings\.html#reports'\)/);
  assert.match(read('website-settings.html'), /<a href="\/menu-admin\.html" data-roles="Owner,Manager" hidden>Menu manager<\/a>/);
  assert.match(read('menu-admin.html'), /class="back-to-settings" href="\/website-settings\.html#delivery"/);
  assert.match(read('pos-navigation.js'), /'\/menu-admin\.html'/);
  assert.match(read('end-of-day.html'), /href="\/website-settings\.html#reports">Back to reports/);
});
