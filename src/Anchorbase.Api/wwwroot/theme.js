// Light or dark on every page. Runs in <head> so the page never flashes the wrong theme. The choice is shared by
// the website, sign-in pages, studio and outbox. Dark is the look Anchorbase is designed around, so it is the default.
(() => {
  'use strict';
  const KEY = 'anchorbase.theme';
  const root = document.documentElement;
  root.dataset.theme = localStorage.getItem(KEY) === 'light' ? 'light' : 'dark';

  function draw() {
    const dark = root.dataset.theme === 'dark';
    document.querySelectorAll('[data-theme-toggle]').forEach((b) => {
      b.replaceChildren(window.anchorbaseIcon(dark ? 'sun' : 'moon', 17));
      b.title = dark ? 'Light mode' : 'Dark mode';
      b.setAttribute('aria-label', dark ? 'Switch to light mode' : 'Switch to dark mode');
    });
  }

  /** Switches theme. Where the browser can, the new theme opens outwards from `from`, the button that was pressed. */
  function toggle(from) {
    const next = root.dataset.theme === 'dark' ? 'light' : 'dark';
    const apply = () => { root.dataset.theme = next; draw(); };
    localStorage.setItem(KEY, next);
    if (!from || !document.startViewTransition || window.matchMedia('(prefers-reduced-motion: reduce)').matches) { apply(); return; }

    const box = from.getBoundingClientRect();
    const x = box.left + box.width / 2;
    const y = box.top + box.height / 2;
    const reach = Math.hypot(Math.max(x, window.innerWidth - x), Math.max(y, window.innerHeight - y));
    document.startViewTransition(apply).ready.then(() => root.animate(
      { clipPath: [`circle(0 at ${x}px ${y}px)`, `circle(${reach}px at ${x}px ${y}px)`] },
      { duration: 650, easing: 'cubic-bezier(.3, .7, .2, 1)', pseudoElement: '::view-transition-new(root)' })).catch(() => {});
  }

  document.addEventListener('click', (e) => {
    const button = e.target.closest && e.target.closest('[data-theme-toggle]');
    if (button) toggle(button);
  });
  document.addEventListener('DOMContentLoaded', draw);
  window.anchorbaseTheme = { draw };

  // The glow on a lacquer panel follows the pointer.
  document.addEventListener('pointermove', (e) => {
    const panel = e.target.closest && e.target.closest('.lacquer');
    if (!panel) return;
    const box = panel.getBoundingClientRect();
    panel.style.setProperty('--x', `${e.clientX - box.left}px`);
    panel.style.setProperty('--y', `${e.clientY - box.top}px`);
  }, { passive: true });
})();
