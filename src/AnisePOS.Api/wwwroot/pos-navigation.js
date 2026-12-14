(() => {
  // Use the same domestic number for Caller ID and manual POS phone entry.
  window.aniseNormalizePosPhone = value => {
    if (typeof value !== 'string') return null;
    let phone = value.trim().replace(/[\s().-]/g, '');
    if (phone.startsWith('0044')) phone = '+44' + phone.slice(4);
    if (phone.startsWith('+44')) phone = '0' + phone.slice(3).replace(/^0/, '');
    else if (/^44[123789]\d{9}$/.test(phone)) phone = '0' + phone.slice(2);
    return /^0[123789]\d{9}$/.test(phone) ? phone : null;
  };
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
      document.querySelectorAll('.pos-navigation [data-roles], a[href="/postcode-streets.html"][data-roles]')
        .forEach(link => { link.hidden = !link.dataset.roles.split(',').includes(staff.role); });
      const alerts = document.createElement('script'); alerts.src = '/pos-alerts.js?v=4'; document.head.append(alerts);
      const calls = document.createElement('script'); calls.src = '/caller-notifications.js?v=6'; document.head.append(calls);
    })
    .catch(() => {});
})();
