import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';

const web = path.resolve('src/AnisePOS.Api/wwwroot');
const read = name => fs.readFileSync(path.join(web, name), 'utf8');

test('every shared POS navigation shows Reports and Settings with role limits', () => {
  const pages = ['pos.html', 'orders.html', 'history.html', 'customers.html', 'website-settings.html', 'promotions.html', 'postcode-streets.html'];
  const expected = ['/pos.html', '/orders.html', '/history.html', '/website-settings.html#reports', '/website-settings.html'];
  for (const page of pages) {
    const nav = read(page).match(/<nav class="pos-navigation"[^>]*>(.*?)<\/nav>/s)?.[1];
    assert.ok(nav, `${page} has shared navigation`);
    const links = [...nav.matchAll(/<a\s+([^>]+)>/g)].map(([, attributes]) => ({
      href: attributes.match(/href="([^"]+)"/)?.[1],
      roles: attributes.match(/data-roles="([^"]+)"/)?.[1],
    }));
    assert.deepEqual(links.map(link => link.href), expected, page);
    assert.equal(links[3].roles, 'Owner,Manager', page);
    assert.equal(links[4].roles, 'Owner,Manager,Cashier', page);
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
    renderMenu: () => {rendered = true;}, restoreDraft: () => {},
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
  const ids = ['delivery', 'ordering', 'promo-codes', 'promotions', 'printer', 'pos-settings', 'staff-management', 'reports', 'menu-manager', 'customer-access'];
  const sections = ids.map(id => ({id, hidden: true}));
  const links = ids.map(id => ({href: `#${id}`, attrs: new Map(), getAttribute(name) {return name === 'href' ? this.href : this.attrs.get(name)}, setAttribute(name, value) {this.attrs.set(name, value)}, removeAttribute(name) {this.attrs.delete(name)}}));
  const events = new Map();
  const calls = [];
  const scripts = [];
  const location = {pathname: '/website-settings.html', search: '', hash: '#staff-management'};
  const window = {settingsRole: 'Manager', addEventListener: (name, listener) => events.set(name, listener), initDeliverySettings: () => calls.push('delivery'), initStaffSettings: () => calls.push('staff'), initReportsSettings: () => calls.push('reports')};
  const title = {textContent: ''}, intro = {hidden: false};
  const customerLink = {attrs: new Map(), setAttribute(name, value) {this.attrs.set(name, value)}, removeAttribute(name) {this.attrs.delete(name)}};
  const document = {title: '', querySelector: selector => selector === 'header h1' ? title : selector === '.intro' ? intro : customerLink, querySelectorAll: selector => selector === '.settings-section' ? sections : links, createElement: () => ({}), head: {append: script => scripts.push(script)}, body: {classList: {toggle: (name, enabled) => calls.push(`${name}:${enabled}`)}}};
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
  assert.equal(title.textContent, 'Reports');
  assert.equal(intro.hidden, true);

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

  window.settingsRole = 'Cashier';
  location.hash = '#reports';
  events.get('hashchange')();
  assert.equal(location.hash, '#customer-access');
  assert.equal(sections.find(section => !section.hidden)?.id, 'customer-access');
  assert.equal(title.textContent, 'Settings');
  assert.equal(customerLink.attrs.get('aria-current'), 'location');
});

test('POS settings links follow the requested order', () => {
  const html = read('website-settings.html');
  const group = html.match(/<div class="settings-nav-group"><span>POS settings<\/span>(.*?)<\/div>/)?.[1];
  assert.ok(group);
  assert.deepEqual([...group.matchAll(/<a [^>]*>([^<]+)<\/a>/g)].map(([, label]) => label),
    ['Menu manager', 'Customer', 'Postcode Streets', 'Staff', 'Receipt printer', 'Notifications']);
  assert.match(group, /href="\/customers\.html">Customer<\/a>/);
  assert.match(group, /href="\/postcode-streets\.html" data-roles="Owner,Manager" hidden>Postcode Streets<\/a>/);
  assert.match(read('customers.html'), /href="\/postcode-streets\.html" data-roles="Owner,Manager" hidden>Manage postcode streets<\/a>/);
  assert.match(read('pos-navigation.js'), /'\/customers\.html'\]/);
});

test('postcode management links outside the header respect staff roles', async () => {
  for (const role of ['Owner', 'Manager', 'Cashier', null]) {
    for (const page of ['customers.html', 'website-settings.html']) {
      const html = read(page);
      assert.match(html, /href="\/postcode-streets\.html" data-roles="Owner,Manager" hidden>/);
      const headerLinks = [
        {hidden: true, inNav: true, href: '/website-settings.html#reports', dataset: {roles: 'Owner,Manager'}},
        {hidden: true, inNav: true, href: '/website-settings.html', dataset: {roles: 'Owner,Manager,Cashier'}},
      ];
      const postcodeLink = {hidden: true, inNav: false, href: '/postcode-streets.html', dataset: {roles: 'Owner,Manager'}};
      const unrelatedLink = {hidden: true, inNav: false, href: '#printer', dataset: {roles: 'Owner,Manager'}};
      const nav = {closest: () => ({offsetHeight: 68}), querySelectorAll: () => []};
      const document = {
        querySelector: () => nav,
        querySelectorAll: selector => [...headerLinks, postcodeLink, unrelatedLink].filter(link =>
          selector.split(',').some(part => {
            const href = part.match(/href="([^"]+)"/)?.[1];
            return (!part.includes('.pos-navigation') || link.inNav)
              && (!href || href === link.href)
              && (!part.includes('[data-roles]') || !!link.dataset.roles);
          })),
        documentElement: {style: {setProperty() {}}},
        head: {append() {}},
        createElement: () => ({}),
      };
      vm.runInNewContext(read('pos-navigation.js'), {
        window: {addEventListener() {}}, document,
        location: {pathname: `/${page}`, hash: ''},
        fetch: async () => role ? {ok: true, json: async () => ({role})} : {ok: false},
      });
      await new Promise(resolve => setImmediate(resolve));
      assert.equal(postcodeLink.hidden, role !== 'Owner' && role !== 'Manager', `${page}: ${role}`);
      assert.equal(headerLinks[0].hidden, role !== 'Owner' && role !== 'Manager');
      assert.equal(headerLinks[1].hidden, role === null);
      assert.equal(unrelatedLink.hidden, true, 'other settings links are not changed by the shared script');
    }
  }
});

test('main navigation highlights Reports separately and treats Customer as Settings', async () => {
  const code = read('pos-navigation.js');
  for (const [pathname, hash, active] of [
    ['/website-settings.html', '#reports', '/website-settings.html#reports'],
    ['/customers.html', '', '/website-settings.html'],
  ]) {
    const links = ['/pos.html', '/orders.html', '/history.html', '/website-settings.html#reports', '/website-settings.html']
      .map((href, index) => ({href, dataset: {roles: index === 3 ? 'Owner,Manager' : 'Owner,Manager,Cashier'}, attrs: new Map(), getAttribute(name) {return name === 'href' ? href : this.attrs.get(name)}, setAttribute(name, value) {this.attrs.set(name, value)}, removeAttribute(name) {this.attrs.delete(name)}}));
    const nav = {closest: () => ({offsetHeight: 68}), querySelectorAll: selector => selector === 'a' ? links : links.slice(3)};
    const events = new Map();
    const location = {pathname, hash};
    const window = {addEventListener: (name, listener) => events.set(name, listener)};
    const document = {querySelector: () => nav, querySelectorAll: () => links.slice(3), documentElement: {style: {setProperty() {}}}, head: {append() {}}, createElement: () => ({})};
    vm.runInNewContext(code, {window, document, location, fetch: async () => ({ok: true, json: async () => ({role: 'Cashier'})})});
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(links.find(link => link.href === active).attrs.get('aria-current'), 'page');
    assert.equal(links[3].hidden, true, 'Cashiers cannot access Reports');
    assert.equal(links[4].hidden, false, 'Cashiers retain Settings access');
    if (pathname === '/website-settings.html') {
      location.hash = '#delivery';
      events.get('hashchange')();
      assert.equal(links[4].attrs.get('aria-current'), 'page');
      assert.equal(links[3].attrs.has('aria-current'), false);
    }
  }
});

test('legacy links replace history and menu management is a Settings section', () => {
  assert.match(read('staff-admin.html'), /location\.replace\('\/website-settings\.html#staff-management'\)/);
  assert.match(read('reports.html'), /location\.replace\('\/website-settings\.html#reports'\)/);
  assert.match(read('website-settings.html'), /<a href="#menu-manager" data-roles="Owner,Manager" hidden>Menu manager<\/a>/);
  assert.match(read('website-settings.html'), /id="menu-manager" aria-labelledby="menu-manager-heading" hidden/);
  assert.match(read('menu-admin.html'), /location\.replace\('\/website-settings\.html#menu-manager'\)/);
  assert.match(read('end-of-day.html'), /href="\/website-settings\.html#reports">Back to reports/);
});
