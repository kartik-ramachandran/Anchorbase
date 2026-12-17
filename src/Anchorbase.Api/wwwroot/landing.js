// The landing page: icons, the approval you can try, and the sample realtime stream.
(() => {
  'use strict';
  const $ = (selector) => document.querySelector(selector);
  const moves = !window.matchMedia('(prefers-reduced-motion: reduce)').matches;

  document.querySelectorAll('[data-icon]').forEach((el) => el.replaceChildren(window.anchorbaseIcon(el.dataset.icon, Number(el.dataset.size) || 20)));

  // Signed in already: the logo goes to the studio, and so does the nav.
  fetch('/auth/me', { credentials: 'same-origin' }).then((r) => (r.ok ? r.json() : null)).then((me) => {
    if (!me) return;
    document.querySelectorAll('a.logo').forEach((a) => { a.href = '/app'; a.setAttribute('aria-label', 'Anchorbase: open the studio'); });
    $('.nav-actions a[href="/login"]')?.remove();
    const start = $('.nav-actions a[href="/signup"]');
    if (start) { start.href = '/app'; start.textContent = 'Open studio'; }
  }).catch(() => {});

  const nav = $('.site-nav');
  const onScroll = () => nav.classList.toggle('scrolled', window.scrollY > 12);
  window.addEventListener('scroll', onScroll, { passive: true });
  onScroll();

  // ---------------------------------------------------------------- Try an approval

  const demo = $('[data-demo]');
  const actions = $('[data-demo-actions]');
  const chain = $('[data-demo-chain]');
  const status = $('[data-demo-state]');
  const waiting = [...actions.children];

  function decide(approved) {
    demo.dataset.demo = approved ? 'applied' : 'rejected';
    status.className = `tag ${approved ? 'ok' : 'bad'}`;
    status.textContent = approved ? 'Applied by you' : 'Rejected by you';

    const link = document.createElement('li');
    link.className = 'new';
    for (const [tag, text] of [['b', '#2,481'], ['span', approved ? 'approved by you' : 'rejected by you'], ['code', approved ? '9f3a…c21e' : '1d85…06fb']]) {
      link.append(Object.assign(document.createElement(tag), { textContent: text }));
    }
    const next = chain.querySelector('.next');
    next.replaceWith(link);

    const again = Object.assign(document.createElement('button'), { type: 'button', className: 'btn', textContent: 'Try again' });
    again.addEventListener('click', () => {
      link.replaceWith(next);
      demo.dataset.demo = '';
      status.className = 'tag wait';
      status.textContent = 'Waiting for you';
      actions.replaceChildren(...waiting);
      waiting[0].focus();
    });
    const said = Object.assign(document.createElement('span'), {
      className: 'ask-hint',
      textContent: approved ? 'Done, and on the record.' : 'Nothing changed. That is on the record too.',
    });
    actions.replaceChildren(again, said);
    again.focus();
  }

  $('[data-demo-approve]').addEventListener('click', () => decide(true));
  $('[data-demo-reject]').addEventListener('click', () => decide(false));

  // ---------------------------------------------------------------- Octa

  const mascot = window.anchorbaseMascot;
  const once = (el, fn) => {
    const seen = new IntersectionObserver(([entry]) => { if (entry.isIntersecting) { seen.disconnect(); fn(); } }, { threshold: 0.6 });
    seen.observe(el);
  };
  if (mascot) {
    const small = window.matchMedia('(max-width: 640px)').matches;
    const perched = mascot($('.ask-octa'), { size: small ? 96 : 142, sayAt: 'left' });
    once(demo, () => setTimeout(() => {
      if (demo.dataset.demo) return;
      perched.lookAt($('[data-demo-approve]'), 3400).say('An agent wants to 10× a credit limit. Your call.', 4200);
    }, 1400));
    demo.addEventListener('click', (e) => {
      if (e.target.closest('[data-demo-approve]')) perched.mood('happy', 2600).say('Applied. It’s on the record.', 2600);
      else if (e.target.closest('[data-demo-reject]')) perched.mood('happy', 2600).say('Blocked. That’s on the record too.', 2600);
      else if (e.target.textContent === 'Try again') perched.mood('idle').say('Again? Go on.', 1800);
    });

    const big = mascot($('.final-octa'), { size: small ? 150 : 250 });
    once($('.final-octa'), () => setTimeout(() => big.say('Hi, I’m Octa. I keep agents anchored.', 3600), 500));
  }

  // ---------------------------------------------------------------- Sample stream

  const stream = $('[data-stream]');
  const events = [
    ['agent', 'propose', 'ACC-120'], ['person', 'approve', 'ACC-120'], ['person', 'insert', 'ACC-123'],
    ['agent', 'update', 'ACC-119'], ['agent', 'propose', 'ACC-121'], ['person', 'reject', 'ACC-121'],
  ];
  let at = 0;
  let visible = false;
  new IntersectionObserver(([entry]) => { visible = entry.isIntersecting; }).observe(stream);
  if (moves) {
    setInterval(() => {
      if (!visible || document.hidden) return;
      const [who, verb, row] = events[at++ % events.length];
      const li = document.createElement('li');
      li.className = 'new';
      li.append(
        Object.assign(document.createElement('em'), { className: who, textContent: who }),
        Object.assign(document.createElement('code'), { textContent: verb }), ` ${row}`);
      stream.prepend(li);
      while (stream.children.length > 3) stream.lastChild.remove();
    }, 1900);
  }
})();
