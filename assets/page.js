// The overview site: theme, Octa, the approval card you can try, the screenshot viewer and gentle entrances.
(() => {
  'use strict';
  const root = document.documentElement;
  const KEY = 'anchorbase.theme';
  const SUN = '<svg viewBox="0 0 256 256" fill="currentColor" aria-hidden="true"><path d="M120 40V16a8 8 0 0 1 16 0v24a8 8 0 0 1-16 0Zm72 88a64 64 0 1 1-64-64 64.07 64.07 0 0 1 64 64Zm-16 0a48 48 0 1 0-48 48 48.05 48.05 0 0 0 48-48ZM58.34 69.66a8 8 0 0 0 11.32-11.32l-16-16a8 8 0 0 0-11.32 11.32Zm0 116.68-16 16a8 8 0 0 0 11.32 11.32l16-16a8 8 0 0 0-11.32-11.32ZM192 72a8 8 0 0 0 5.66-2.34l16-16a8 8 0 0 0-11.32-11.32l-16 16A8 8 0 0 0 192 72Zm5.66 114.34a8 8 0 0 0-11.32 11.32l16 16a8 8 0 0 0 11.32-11.32ZM48 128a8 8 0 0 0-8-8H16a8 8 0 0 0 0 16h24a8 8 0 0 0 8-8Zm80 80a8 8 0 0 0-8 8v24a8 8 0 0 0 16 0v-24a8 8 0 0 0-8-8Zm112-88h-24a8 8 0 0 0 0 16h24a8 8 0 0 0 0-16Z"/></svg>';
  const MOON = '<svg viewBox="0 0 256 256" fill="currentColor" aria-hidden="true"><path d="M233.54 142.23a8 8 0 0 0-8-2 88.08 88.08 0 0 1-109.8-109.8 8 8 0 0 0-10-10 104.84 104.84 0 0 0-52.91 37A104 104 0 0 0 136 224a103.09 103.09 0 0 0 62.52-20.88 104.84 104.84 0 0 0 37-52.91 8 8 0 0 0-1.98-7.98Zm-44.64 48.11A88 88 0 0 1 65.66 67.11a89 89 0 0 1 31.4-26A106 106 0 0 0 96 56a104.11 104.11 0 0 0 104 104 106 106 0 0 0 14.92-1.06 89 89 0 0 1-26.02 31.4Z"/></svg>';

  // ---------------------------------------------------------------- Theme (shared with the Anchorbase studio's choice)
  function drawToggle() {
    const dark = root.dataset.theme !== 'light';
    document.querySelectorAll('[data-theme-toggle]').forEach((b) => {
      b.innerHTML = dark ? SUN : MOON;
      b.setAttribute('aria-label', dark ? 'Switch to light mode' : 'Switch to dark mode');
      b.title = dark ? 'Light mode' : 'Dark mode';
    });
  }
  document.addEventListener('click', (e) => {
    const b = e.target.closest('[data-theme-toggle]');
    if (!b) return;
    const next = root.dataset.theme === 'light' ? 'dark' : 'light';
    try { localStorage.setItem(KEY, next); } catch { /* private mode */ }
    const apply = () => { root.dataset.theme = next; drawToggle(); };
    if (document.startViewTransition && !matchMedia('(prefers-reduced-motion: reduce)').matches) document.startViewTransition(apply); else apply();
  });

  document.addEventListener('DOMContentLoaded', () => {
    drawToggle();

    // ---------------------------------------------------------------- Octa
    const spot = document.querySelector('.octa-spot');
    const octa = spot && window.anchorbaseMascot ? window.anchorbaseMascot(spot, {
      size: innerWidth < 640 ? 96 : 132, sayAt: 'left',
      lines: ['Agents move fast. I keep them anchored.', 'Every change has a reason and a name.', 'Edit the database behind my back? I will notice.', 'Nothing an agent asks for happens until you say so.'],
    }) : null;
    if (octa) setTimeout(() => octa.say('An agent wants to 10× a credit limit. Your call.', 4200), 900);

    // ---------------------------------------------------------------- The approval card in the hero: try it.
    const ask = document.querySelector('.ask');
    if (ask) {
      const tag = ask.querySelector('.tag');
      const note = ask.querySelector('.note');
      const last = ask.querySelector('.chain .pending');
      const decide = (ok) => {
        ask.classList.remove('decided-ok', 'decided-no');
        ask.classList.add(ok ? 'decided-ok' : 'decided-no');
        tag.textContent = ok ? 'Approved by you' : 'Rejected by you';
        note.textContent = ok ? 'Applied, and on the record.' : 'Nothing changed. The agent is told why.';
        last.innerHTML = `<b>#2,481</b> ${ok ? 'proposal.approved' : 'proposal.rejected'} · you <i>${ok ? 'c7f2…91ab' : '5d0e…a4c3'}</i>`;
        if (octa) { octa.mood(ok ? 'happy' : 'alert', 2200); octa.say(ok ? 'Approved, with your name on it.' : 'Rejected. The limit stays at 5,000.', 2800); }
      };
      ask.querySelector('[data-approve]').addEventListener('click', () => decide(true));
      ask.querySelector('[data-reject]').addEventListener('click', () => decide(false));
    }

    // ---------------------------------------------------------------- Screenshots open full size.
    // The arrow keys move to the previous or next screenshot while one is open.
    const view = document.querySelector('dialog.view');
    const all = [...document.querySelectorAll('.shot button')];
    let at = 0;
    const showShot = (i) => {
      at = (i + all.length) % all.length;
      const b = all[at];
      const img = b.querySelector('img');
      view.querySelector('img').src = img.src;
      view.querySelector('img').alt = img.alt;
      view.querySelector('p').innerHTML = '';
      const count = document.createElement('span');
      count.className = 'count';
      count.textContent = `${at + 1} / ${all.length}`;
      view.querySelector('p').append(count, b.parentElement.querySelector('figcaption').textContent);
      if (!view.open) view.showModal();
    };
    all.forEach((b, i) => b.addEventListener('click', () => showShot(i)));
    view?.addEventListener('click', (e) => { if (e.target === view) view.close(); });
    view?.querySelector('[data-prev]').addEventListener('click', () => showShot(at - 1));
    view?.querySelector('[data-next]').addEventListener('click', () => showShot(at + 1));
    view?.addEventListener('keydown', (e) => {
      if (e.key === 'ArrowRight') { e.preventDefault(); showShot(at + 1); }
      if (e.key === 'ArrowLeft') { e.preventDefault(); showShot(at - 1); }
    });

    // ---------------------------------------------------------------- Entrances, and where you are in the nav.
    const io = new IntersectionObserver((entries) => entries.forEach((e) => { if (e.isIntersecting) { e.target.classList.add('in'); io.unobserve(e.target); } }), { rootMargin: '0px 0px -8% 0px' });
    document.querySelectorAll('.rise').forEach((el) => io.observe(el));
    const links = [...document.querySelectorAll('.top nav a')];
    const spy = new IntersectionObserver((entries) => entries.forEach((e) => {
      if (!e.isIntersecting) return;
      links.forEach((a) => a.classList.toggle('here', a.getAttribute('href') === `#${e.target.id}`));
    }), { rootMargin: '-45% 0px -50% 0px' });
    document.querySelectorAll('section[id]').forEach((s) => spy.observe(s));
  });
})();
