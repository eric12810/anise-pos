(() => {
  const nav = document.querySelector('.pos-navigation');
  if (!nav) return;
  const header = nav.closest('header');
  const updateHeight = () => document.documentElement.style.setProperty('--pos-header-height', header.offsetHeight + 'px');
  if (window.ResizeObserver) new ResizeObserver(updateHeight).observe(header);
  else window.addEventListener('resize', updateHeight);
  updateHeight();
  const settingsPages = new Set(['/promotions.html', '/postcode-streets.html', '/customers.html']);
  const path = location.pathname === '/website-settings.html' && location.hash === '#reports'
    ? '/website-settings.html#reports'
    : settingsPages.has(location.pathname) ? '/website-settings.html' : location.pathname;
  nav.querySelectorAll('a').forEach(link => { if (link.getAttribute('href') === path) link.setAttribute('aria-current', 'page'); });
  window.addEventListener('hashchange', () => {
    if (location.pathname !== '/website-settings.html') return;
    nav.querySelectorAll('a').forEach(link => {
      if (link.getAttribute('href') === (location.hash === '#reports' ? '/website-settings.html#reports' : '/website-settings.html'))
        link.setAttribute('aria-current', 'page');
      else link.removeAttribute('aria-current');
    });
  });
  fetch('/api/staff/me', {credentials:'same-origin', cache:'no-store'})
    .then(response => response.ok ? response.json() : null)
    .then(staff => {
      if (!staff) return;
      nav.querySelectorAll('[data-roles]').forEach(link => { link.hidden = !link.dataset.roles.split(',').includes(staff.role); });
      const alerts = document.createElement('script'); alerts.src = '/pos-alerts.js?v=4'; document.head.append(alerts);
      const calls = document.createElement('script'); calls.src = '/caller-notifications.js?v=5'; document.head.append(calls);
    })
    .catch(() => {});
})();
