(() => {
  const nav = document.querySelector('.pos-navigation');
  if (!nav) return;
  const header = nav.closest('header');
  if (!nav.querySelector('a[href="/customers.html"]')) {
    const customerLink = document.createElement('a');
    customerLink.href = '/customers.html';
    customerLink.textContent = 'Customers';
    customerLink.dataset.roles = 'Owner,Manager,Cashier';
    customerLink.hidden = true;
    nav.querySelector('a[href="/menu-admin.html"]')?.before(customerLink);
  }
  const updateHeight = () => document.documentElement.style.setProperty('--pos-header-height', header.offsetHeight + 'px');
  if (window.ResizeObserver) new ResizeObserver(updateHeight).observe(header);
  else window.addEventListener('resize', updateHeight);
  updateHeight();
  const path = location.pathname === '/promotions.html' ? '/website-settings.html' : location.pathname;
  nav.querySelectorAll('a').forEach(link => { if (link.getAttribute('href') === path) link.setAttribute('aria-current', 'page'); });
  fetch('/api/staff/me', {credentials:'same-origin', cache:'no-store'})
    .then(response => response.ok ? response.json() : null)
    .then(staff => {
      if (!staff) return;
      nav.querySelectorAll('[data-roles]').forEach(link => { link.hidden = !link.dataset.roles.split(',').includes(staff.role); });
      const alerts = document.createElement('script'); alerts.src = '/pos-alerts.js?v=3'; document.head.append(alerts);
      const calls = document.createElement('script'); calls.src = '/caller-notifications.js?v=5'; document.head.append(calls);
    })
    .catch(() => {});
})();
