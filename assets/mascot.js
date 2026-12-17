// Octa, the Anchorbase mascot: a glass jellyfish whose longest arm carries the anchor. Agents move; Octa keeps
// them anchored.
//
// Drawn and animated here as SVG; nothing is loaded from anywhere else. Moods: idle, happy, sad, thinking, alert,
// sleep, shy and waiting. Use it from script with anchorbaseMascot(element, { size, mood, say, lines }), or mark an
// element with data-mascot (and data-size, data-mood, data-say="left|top") and it starts by itself.
(() => {
  'use strict';
  const NS = 'http://www.w3.org/2000/svg';
  const VIEW = { x: -112, y: -132, w: 224, h: 330 };
  const reduced = window.matchMedia('(prefers-reduced-motion: reduce)');
  const instances = new Set();
  const pointer = { x: 0, y: 0, at: -1e9 };
  let uid = 0;

  window.addEventListener('pointermove', (e) => { pointer.x = e.clientX; pointer.y = e.clientY; pointer.at = performance.now(); }, { passive: true });

  function svg(tag, attrs, parent) {
    const node = document.createElementNS(NS, tag);
    for (const [k, v] of Object.entries(attrs || {})) node.setAttribute(k, v);
    if (parent) parent.append(node);
    return node;
  }

  function gradient(defs, kind, id, attrs, stops) {
    const g = svg(kind, { id, ...attrs }, defs);
    for (const [offset, color, opacity = 1] of stops) svg('stop', { offset, 'stop-color': color, 'stop-opacity': opacity }, g);
    return g;
  }

  // The arms: outer frills, the inner ribbons, and the middle one that holds the anchor.
  const ARMS = [
    { x: -62, len: 96, w: 4, amp: 11, ph: 0.3, k: 4.8, op: 0.6 },
    { x: -44, len: 124, w: 11, amp: 14, ph: 1.2, k: 4.0, op: 0.85, frill: 1 },
    { x: -22, len: 108, w: 9, amp: 12, ph: 2.4, k: 4.4, op: 0.92, frill: 1 },
    { x: 0, len: 128, w: 7, amp: 7, ph: 0.8, k: 3.4, op: 1, anchor: true },
    { x: 22, len: 112, w: 9, amp: 12, ph: 3.3, k: 4.4, op: 0.92, frill: 1 },
    { x: 44, len: 120, w: 11, amp: 14, ph: 4.1, k: 4.0, op: 0.85, frill: 1 },
    { x: 62, len: 92, w: 4, amp: 11, ph: 5.2, k: 4.8, op: 0.6 },
  ];
  const FILAMENTS = [
    { x: -70, len: 140, amp: 16, ph: 0.9 }, { x: -32, len: 150, amp: 14, ph: 2.2 },
    { x: 32, len: 146, amp: 14, ph: 3.7 }, { x: 70, len: 136, amp: 16, ph: 5.0 },
  ];

  const MOUTHS = {
    idle: 'M -5.5 -9 Q 0 -5.5 5.5 -9',
    happy: 'M -9.5 -10.5 Q 0 1.5 9.5 -10.5 Z',
    sad: 'M -6 -5.5 Q 0 -10 6 -5.5',
    thinking: 'M -5 -7.5 L 5 -9',
    alert: 'M -3.2 -8 a 3.2 3.6 0 1 0 6.4 0 a 3.2 3.6 0 1 0 -6.4 0',
    sleep: 'M -3.5 -8.5 Q 0 -6.5 3.5 -8.5',
    shy: 'M -4 -9 Q 0 -6.5 4 -9',
    waiting: 'M -5 -8.5 Q 0 -6.5 5 -8.5',
  };
  const DEFAULT_LINES = [
    'Hi, I’m Octa.', 'I keep agents anchored.', 'Every change, on the record.',
    'Agents propose. You decide.', 'Boop received. Audited, obviously.', 'Hash-chained and happy.',
  ];

  function create(host, opts = {}) {
    if (host.octa) return host.octa;
    const id = `octa${++uid}`;
    const size = opts.size || Number(host.dataset.size) || 160;
    let base = opts.mood || host.dataset.mood || 'idle';
    let mood = base;
    let moodUntil = 0;
    let moodSince = 0;
    let lookTarget = null;
    let lookUntil = 0;
    let squishAt = -1e9;
    let visible = false;
    let running = false;
    let last = 0;
    let started = performance.now();
    let nextBlink = 1.5;
    let blinkAt = -10;
    let nextBubble = 0;
    let nextZ = 0;
    const eye = { x: 0, y: 0 };
    const lines = opts.lines || DEFAULT_LINES;
    let lineAt = Math.floor(Math.random() * lines.length);

    host.classList.add('octa');
    host.style.width = `${size}px`;
    host.style.height = `${Math.round(size * VIEW.h / VIEW.w)}px`;
    if (opts.interactive !== false) host.dataset.interactive = '';

    const root = svg('svg', { viewBox: `${VIEW.x} ${VIEW.y} ${VIEW.w} ${VIEW.h}`, role: 'img', 'aria-label': 'Octa, the Anchorbase mascot', focusable: 'false' });
    const defs = svg('defs', null, root);
    gradient(defs, 'linearGradient', `${id}-bell`, { x1: '0.1', y1: '0', x2: '0.9', y2: '1' },
      [['0', '#f2ffc8'], ['0.38', '#d2ff4f'], ['0.72', '#5fd69a'], ['1', '#1b6b4a']]);
    gradient(defs, 'radialGradient', `${id}-sheen`, { cx: '0.38', cy: '0.12', r: '0.75' },
      [['0', '#ffffff', 0.55], ['0.45', '#ffffff', 0.08], ['1', '#ffffff', 0]]);
    gradient(defs, 'radialGradient', `${id}-core`, { cx: '0.5', cy: '0.92', r: '0.62' },
      [['0', '#fbffe8', 0.75], ['0.4', '#e2ff8a', 0.3], ['1', '#7af0b8', 0]]);
    gradient(defs, 'linearGradient', `${id}-visor`, { x1: '0', y1: '0', x2: '0', y2: '1' },
      [['0', '#14392a'], ['0.6', '#081a12'], ['1', '#050f0a']]);
    gradient(defs, 'linearGradient', `${id}-arm`, { gradientUnits: 'userSpaceOnUse', x1: '0', y1: '10', x2: '0', y2: '150' },
      [['0', '#c8fb7a', 0.95], ['0.55', '#5fd69a', 0.55], ['1', '#2fae78', 0]]);
    gradient(defs, 'linearGradient', `${id}-fil`, { gradientUnits: 'userSpaceOnUse', x1: '0', y1: '10', x2: '0', y2: '170' },
      [['0', '#eaffc0', 0.8], ['1', '#7af0b8', 0]]);
    gradient(defs, 'linearGradient', `${id}-anchor`, { x1: '0', y1: '0', x2: '1', y2: '1' },
      [['0', '#f4ffd0'], ['0.5', '#d2ff4f'], ['1', '#4cc98a']]);
    gradient(defs, 'radialGradient', `${id}-glow`, { cx: '0.5', cy: '0.5', r: '0.5' },
      [['0', '#c8ff5a', 0.42], ['0.55', '#7af0b8', 0.13], ['1', '#7af0b8', 0]]);
    gradient(defs, 'radialGradient', `${id}-alarm`, { cx: '0.5', cy: '0.5', r: '0.5' },
      [['0', '#ff6b4a', 0.7], ['0.55', '#ff4a2a', 0.2], ['1', '#ff4a2a', 0]]);
    const glowFilter = svg('filter', { id: `${id}-lit`, x: '-50%', y: '-50%', width: '200%', height: '200%' }, defs);
    svg('feGaussianBlur', { stdDeviation: '2.6', result: 'b' }, glowFilter);
    const merge = svg('feMerge', null, glowFilter);
    svg('feMergeNode', { in: 'b' }, merge);
    svg('feMergeNode', { in: 'SourceGraphic' }, merge);
    const soft = svg('filter', { id: `${id}-soft`, x: '-50%', y: '-50%', width: '200%', height: '200%' }, defs);
    svg('feGaussianBlur', { stdDeviation: '2' }, soft);
    const visorClip = svg('clipPath', { id: `${id}-vclip` }, defs);
    svg('rect', { x: -50, y: -54, width: 100, height: 56, rx: 28 }, visorClip);

    const glow = svg('ellipse', { cx: 0, cy: -24, rx: 112, ry: 104, fill: `url(#${id}-glow)` }, root);
    const bubbles = svg('g', { class: 'k-bubbles' }, root);
    const filaments = FILAMENTS.map(() => svg('path', { fill: 'none', stroke: `url(#${id}-fil)`, 'stroke-width': 1.3, 'stroke-linecap': 'round' }, root));
    const arms = ARMS.map((a) => svg('path', { fill: `url(#${id}-arm)`, opacity: a.op }, root));
    const anchor = svg('g', { filter: `url(#${id}-lit)` }, root);
    const anchorStyle = { fill: 'none', stroke: `url(#${id}-anchor)`, 'stroke-width': 3.6, 'stroke-linecap': 'round', 'stroke-linejoin': 'round' };
    svg('circle', { cx: 0, cy: 3, r: 4.2, ...anchorStyle }, anchor);
    svg('path', { d: 'M 0 7.2 V 34 M -9 13.5 H 9 M -15.5 24 Q -15 35.5 0 35.5 Q 15 35.5 15.5 24 M -19 27.5 L -15.5 22.5 L -11 26.5 M 19 27.5 L 15.5 22.5 L 11 26.5', ...anchorStyle }, anchor);

    const body = svg('g', null, root);
    const bell = svg('path', { fill: `url(#${id}-bell)` }, body);
    const core = svg('path', { fill: `url(#${id}-core)` }, body);
    const sheen = svg('path', { fill: `url(#${id}-sheen)` }, body);
    const rim = svg('path', { fill: 'none', stroke: '#f4ffd8', 'stroke-opacity': 0.42, 'stroke-width': 1.3 }, body);
    svg('path', { d: 'M -52 -40 C -48 -62 -28 -76 -6 -78 C -26 -70 -42 -58 -48 -36 Z', fill: '#ffffff', opacity: 0.38, filter: `url(#${id}-soft)` }, body);
    const visor = svg('rect', { x: -50, y: -54, width: 100, height: 56, rx: 28, fill: `url(#${id}-visor)`, stroke: '#c8f7d8', 'stroke-opacity': 0.34, 'stroke-width': 1.2 }, body);
    const glass = svg('g', { 'clip-path': `url(#${id}-vclip)` }, body);
    svg('path', { d: 'M -40 -60 L -14 -60 L -44 8 L -70 8 Z', fill: '#ffffff', opacity: 0.07 }, glass);
    svg('path', { d: 'M -6 -60 L 2 -60 L -28 8 L -36 8 Z', fill: '#ffffff', opacity: 0.05 }, glass);
    // Lights along the crown, twinkling.
    const lights = [-50, -33, -16, 0, 16, 33, 50].map((x) => {
      const y = -86 + 31 * Math.pow(x / 62, 2) + 7;
      return svg('circle', { cx: x, cy: y.toFixed(2), r: x === 0 ? 2.2 : 1.7, fill: '#f6ffe6', filter: `url(#${id}-lit)` }, body);
    });
    const cheeks = [-1, 1].map((s) => svg('ellipse', { cx: s * 33, cy: -10, rx: 7.5, ry: 3.8, fill: '#ff8a6a', opacity: 0.5, filter: `url(#${id}-soft)` }, body));
    const eyes = svg('g', { filter: `url(#${id}-lit)` }, body);
    const pupils = [-1, 1].map((s) => {
      const g = svg('g', null, eyes);
      const pill = svg('rect', { x: -6.6, y: -11.5, width: 13.2, height: 23, rx: 6.6, fill: '#f0ffe4' }, g);
      const arc = svg('path', { d: 'M -8.5 3 Q 0 -9 8.5 3', fill: 'none', stroke: '#f0ffe4', 'stroke-width': 4.2, 'stroke-linecap': 'round' }, g);
      const shut = svg('path', { d: 'M -8 -1 Q 0 5 8 -1', fill: 'none', stroke: '#f0ffe4', 'stroke-width': 3.6, 'stroke-linecap': 'round' }, g);
      return { g, pill, arc, shut, s };
    });
    const mouth = svg('path', { fill: 'none', stroke: '#f0ffe4', 'stroke-width': 2.6, 'stroke-linecap': 'round', 'stroke-linejoin': 'round', opacity: 0.9 }, eyes);
    const dots = [0, 1, 2].map((i) => svg('circle', { cx: -9 + i * 9, cy: -5, r: 2.4, fill: '#f0ffe4', opacity: 0 }, body));
    const halo = svg('ellipse', { cx: 0, cy: -106, rx: 21, ry: 6, fill: 'none', stroke: `url(#${id}-anchor)`, 'stroke-width': 3.2, filter: `url(#${id}-lit)` }, root);
    const fx = svg('g', null, root);
    host.append(root);

    const bubble = document.createElement('div');
    bubble.className = 'octa-say';
    bubble.dataset.at = opts.sayAt || host.dataset.say || 'top';
    bubble.setAttribute('aria-hidden', 'true');
    host.append(bubble);
    let sayTimer = 0;

    // ---------------------------------------------------------------- Drawing

    function bellPath(a) {
      let d = 'M -76 12 C -80 -48 -44 -86 0 -86 C 44 -86 80 -48 76 12';
      const n = 6;
      const w = 152 / n;
      for (let i = 0; i < n; i++) {
        const x = 76 - i * w;
        d += ` Q ${(x - w / 2).toFixed(2)} ${(12 + a).toFixed(2)} ${(x - w).toFixed(2)} 12`;
      }
      return `${d} Z`;
    }

    function ribbon(rootX, rootY, arm, t, drift) {
      const n = 18;
      const left = [];
      const right = [];
      let px = rootX;
      let py = rootY;
      let angle = 0;
      for (let i = 0; i <= n; i++) {
        const s = i / n;
        const x = rootX + arm.amp * Math.pow(s, 1.25) * Math.sin(t * 1.7 + arm.ph - s * arm.k) + drift * s * s
          + (arm.frill ? arm.amp * 0.3 * Math.pow(s, 0.8) * Math.sin(t * 3.1 + arm.ph * 1.7 - s * 11) : 0);
        const y = rootY + s * arm.len;
        const half = (arm.w * Math.pow(1 - s, 0.85) * (arm.frill ? 0.8 + 0.2 * Math.sin(s * 14 - t * 2.4 + arm.ph) : 1) + 0.45) / 2;
        const dx = x - px;
        const dy = y - py || 1;
        const len = Math.hypot(dx, dy) || 1;
        const nx = -dy / len;
        const ny = dx / len;
        left.push(`${(x + nx * half).toFixed(2)} ${(y + ny * half).toFixed(2)}`);
        right.push(`${(x - nx * half).toFixed(2)} ${(y - ny * half).toFixed(2)}`);
        if (i === n) angle = Math.atan2(dx, dy);
        px = x;
        py = y;
      }
      return { d: `M ${left.join(' L ')} L ${right.reverse().join(' L ')} Z`, end: { x: px, y: py, angle } };
    }

    function filament(rootX, rootY, f, t, drift) {
      let d = '';
      for (let i = 0; i <= 16; i++) {
        const s = i / 16;
        const x = rootX + f.amp * Math.pow(s, 1.2) * Math.sin(t * 1.3 + f.ph - s * 5.2) + drift * s * s * 1.3;
        const y = rootY + s * f.len;
        d += `${i ? ' L' : 'M'} ${x.toFixed(2)} ${y.toFixed(2)}`;
      }
      return d;
    }

    function spark(x, y, scale, delay) {
      const star = svg('path', {
        d: 'M 0 -7 C 1 -1.2 1.2 -1 7 0 C 1.2 1 1 1.2 0 7 C -1 1.2 -1.2 1 -7 0 C -1.2 -1 -1 -1.2 0 -7 Z',
        fill: '#f8ffe0', filter: `url(#${id}-lit)`, class: 'k-spark',
        style: `--x:${x}px;--y:${y}px;--s:${scale};animation-delay:${delay}ms`,
      }, fx);
      setTimeout(() => star.remove(), 1200 + delay);
    }

    function sparkle() {
      if (reduced.matches) return;
      [[-86, -70, 1.1], [84, -84, 0.8], [-70, 10, 0.7], [92, -6, 1], [-20, -124, 0.6], [44, -120, 0.9]]
        .forEach(([x, y, s], i) => spark(x, y, s, i * 55));
    }

    function draw(now) {
      const t = reduced.matches ? 0.9 : (now - started) / 1000;
      if (moodUntil && now > moodUntil) setMood(base);
      const m = mood;
      const since = (now - moodSince) / 1000;

      // Swim: a slow bob, the bell squeezing and opening, faster when happy, slower asleep.
      const pace = m === 'sleep' ? 0.55 : m === 'happy' ? 1.6 : m === 'alert' ? 1.35 : 1;
      const p = Math.sin(t * 2.1 * pace);
      const bob = (m === 'happy' ? -9 : -6) * Math.sin(t * 1.05 * pace) + (m === 'sleep' ? 4 : 0);
      const squish = Math.max(0, 1 - (now - squishAt) / 650);
      const sq = squish ? Math.sin(squish * Math.PI * 3) * squish * 0.14 : 0;
      const sx = 1 + 0.035 * p + sq;
      const sy = 1 - 0.035 * p - sq;
      const shake = m === 'alert' && since < 0.7 ? Math.sin(t * 60) * 2.4 * (1 - since / 0.7) : 0;
      const hop = m === 'happy' && since < 0.6 ? -Math.sin((since / 0.6) * Math.PI) * 14 : 0;
      const y0 = bob + hop;
      body.setAttribute('transform', `translate(${shake.toFixed(2)} ${y0.toFixed(2)}) translate(0 10) scale(${sx.toFixed(4)} ${sy.toFixed(4)}) translate(0 -10)`);
      const path = bellPath(9 + 3.5 * p);
      bell.setAttribute('d', path);
      sheen.setAttribute('d', path);
      core.setAttribute('d', path);
      lights.forEach((l, i) => l.setAttribute('opacity', (m === 'sleep' ? 0.25 : 0.45 + 0.55 * Math.max(0, Math.sin(t * 2.3 - i * 0.8))).toFixed(3)));
      rim.setAttribute('d', path);

      // Arms trail behind the swim.
      const drift = -Math.cos(t * 1.05 * pace) * 7 + shake;
      const hemY = 10 + (13 - 10) * sy + y0;
      ARMS.forEach((a, i) => {
        const r = ribbon(a.x * sx + shake, hemY, a, t * pace, drift);
        arms[i].setAttribute('d', r.d);
        if (a.anchor) anchor.setAttribute('transform', `translate(${r.end.x.toFixed(2)} ${(r.end.y - 3).toFixed(2)}) rotate(${(-r.end.angle * 180 / Math.PI * 0.6).toFixed(2)}) scale(1.3)`);
      });
      FILAMENTS.forEach((f, i) => filaments[i].setAttribute('d', filament(f.x * sx + shake, hemY - 2, f, t * pace, drift)));

      // The halo: a mooring ring floating over the bell; it spins while thinking.
      const haloY = -106 + bob * 1.25 + Math.sin(t * 1.05 * pace - 0.7) * 2 + hop * 0.6;
      halo.setAttribute('cy', haloY.toFixed(2));
      halo.setAttribute('rx', (m === 'thinking' ? Math.max(1.5, 21 * Math.abs(Math.cos(t * 5))) : 21).toFixed(2));
      halo.setAttribute('opacity', m === 'sleep' ? 0.35 : 1);
      halo.setAttribute('transform', `translate(${shake.toFixed(2)} 0)`);

      glow.setAttribute('fill', `url(#${id}-${m === 'alert' ? 'alarm' : 'glow'})`);
      glow.setAttribute('opacity', (0.85 + 0.15 * p + (m === 'alert' ? 0.25 * Math.sin(t * 9) : 0)).toFixed(3));
      visor.setAttribute('stroke', m === 'alert' ? '#ff6b4a' : '#c8f7d8');
      visor.setAttribute('stroke-opacity', m === 'alert' ? 0.9 : 0.34);

      // Eyes: where the pointer is, or what Octa was told to look at, or a slow look around.
      let tx = 0;
      let ty = 0;
      const rect = host.getBoundingClientRect();
      const cx = rect.left + rect.width / 2;
      const cy = rect.top + rect.height * 0.3;
      const target = lookTarget && now < lookUntil && lookTarget.isConnected ? lookTarget.getBoundingClientRect() : null;
      const gaze = target ? { x: target.left + target.width / 2, y: target.top + target.height / 2 }
        : now - pointer.at < 4000 ? pointer : null;
      if (reduced.matches) { /* still */ } else if (m === 'thinking') { tx = 7; ty = -5; } else if (m === 'shy') { tx = -9; ty = 3; } else if (gaze) {
        const dx = gaze.x - cx;
        const dy = gaze.y - cy;
        const d = Math.hypot(dx, dy) || 1;
        const k = Math.min(d / 260, 1);
        tx = (dx / d) * 10 * k;
        ty = (dy / d) * 6 * k;
      } else if (m !== 'sleep') { tx = 6 * Math.sin(t * 0.43); ty = 2.2 * Math.sin(t * 0.71); }
      eye.x += (tx - eye.x) * 0.2;
      eye.y += (ty - eye.y) * 0.2;

      // Blinks, now and then.
      if (!reduced.matches && t > nextBlink) { blinkAt = t; nextBlink = t + 2.2 + Math.random() * 3.6 + (Math.random() < 0.18 ? -1.9 : 0); }
      const bt = (t - blinkAt) / 0.17;
      const blink = bt >= 0 && bt <= 1 ? 1 - Math.sin(bt * Math.PI) * 0.9 : 1;

      const open = m === 'idle' || m === 'thinking' || m === 'alert' || m === 'sad' || m === 'waiting';
      const tall = m === 'alert' ? 1.22 : m === 'sad' ? 0.6 : m === 'thinking' ? 0.82 : 1;
      for (const e of pupils) {
        const ex = e.s * 18 + eye.x + (m === 'sad' ? e.s * 1.5 : 0);
        const ey = -27 + eye.y + (m === 'sad' ? 4 : 0) + (m === 'happy' ? -1 : 0);
        e.g.setAttribute('transform', `translate(${ex.toFixed(2)} ${ey.toFixed(2)})`);
        e.pill.style.display = open ? '' : 'none';
        e.pill.setAttribute('transform', `scale(1 ${(tall * blink).toFixed(3)})${m === 'sad' ? ` rotate(${e.s * -12})` : ''}`);
        e.arc.style.display = m === 'happy' || m === 'shy' ? '' : 'none';
        e.shut.style.display = m === 'sleep' ? '' : 'none';
      }
      mouth.setAttribute('d', MOUTHS[m] || MOUTHS.idle);
      mouth.setAttribute('fill', m === 'happy' ? '#f0ffe4' : 'none');
      mouth.setAttribute('transform', `translate(${(eye.x * 0.6).toFixed(2)} ${(eye.y * 0.4).toFixed(2)})`);
      cheeks.forEach((c) => c.setAttribute('opacity', m === 'shy' || m === 'happy' ? 0.95 : m === 'sleep' ? 0.35 : 0.55));
      dots.forEach((d, i) => d.setAttribute('opacity', m === 'thinking' ? (0.35 + 0.65 * Math.max(0, Math.sin(t * 6 - i * 0.9))).toFixed(3) : 0));
      dots.forEach((d) => d.setAttribute('transform', `translate(0 ${y0.toFixed(2)})`));
      mouth.style.display = m === 'thinking' ? 'none' : '';

      // Bubbles drift up while it swims; z's float off while it sleeps.
      if (!reduced.matches && running) {
        if (t > nextBubble && bubbles.childElementCount < 6 && m !== 'sleep') {
          nextBubble = t + 0.9 + Math.random() * 1.4;
          const b = svg('circle', {
            cx: (Math.random() * 120 - 60).toFixed(1), cy: 40, r: (1.4 + Math.random() * 2.6).toFixed(2),
            fill: 'none', stroke: '#dcffe8', 'stroke-width': 0.9, class: 'k-bubble', style: `animation-duration:${(3.2 + Math.random() * 2).toFixed(2)}s`,
          }, bubbles);
          b.addEventListener('animationend', () => b.remove());
        }
        if (m === 'sleep' && t > nextZ) {
          nextZ = t + 1.5;
          const z = svg('text', { x: 46, y: -64, class: 'k-z', fill: '#e6ffb0' }, fx);
          z.textContent = 'z';
          z.addEventListener('animationend', () => z.remove());
        }
      }
    }

    // ---------------------------------------------------------------- Running

    function frame(now) {
      if (!host.isConnected) { stop(); destroy(); return; }
      if (!running) return;
      requestAnimationFrame(frame);
      if (now - last < 33) return;
      last = now;
      draw(now);
    }

    function start() {
      if (running || reduced.matches) return;
      running = true;
      requestAnimationFrame(frame);
    }
    function stop() { running = false; }
    function sync() { if (visible && !document.hidden) start(); else stop(); }

    const seen = new IntersectionObserver(([entry]) => { visible = entry.isIntersecting; sync(); });
    seen.observe(host);
    const onVisibility = () => sync();
    document.addEventListener('visibilitychange', onVisibility);
    const onMotion = () => { if (reduced.matches) { stop(); draw(performance.now()); } else sync(); };
    reduced.addEventListener('change', onMotion);

    function destroy() {
      seen.disconnect();
      document.removeEventListener('visibilitychange', onVisibility);
      reduced.removeEventListener('change', onMotion);
      instances.delete(api);
    }

    function setMood(m, ms) {
      const changed = m !== mood;
      mood = m;
      moodUntil = ms ? performance.now() + ms : 0;
      if (changed) moodSince = performance.now();
      host.dataset.octaMood = m;
      if (changed && m === 'happy') sparkle();
      if (!running) draw(performance.now());
    }

    function say(text, ms = 3200) {
      clearTimeout(sayTimer);
      bubble.textContent = text;
      bubble.classList.add('show');
      sayTimer = setTimeout(() => bubble.classList.remove('show'), ms);
    }

    if (opts.interactive !== false) {
      host.addEventListener('click', () => {
        squishAt = performance.now();
        if (mood === 'sleep' && base === 'sleep') { setMood('happy', 1800); say(opts.wake || 'Still here. Still watching.', 2600); return; }
        setMood('happy', 1500);
        say(lines[lineAt++ % lines.length], 2600);
      });
    }

    const api = {
      element: host,
      /** Changes mood; with ms, only for that long, then back to the resting mood. */
      mood: (m, ms) => { if (!ms) base = m; setMood(m, ms); return api; },
      /** Shows a short line in a speech bubble. */
      say: (text, ms) => { say(text, ms); return api; },
      /** Looks at an element for a while (as if pointing it out). */
      lookAt: (target, ms = 2600) => { lookTarget = target; lookUntil = performance.now() + ms; return api; },
      boop: () => { squishAt = performance.now(); return api; },
      destroy: () => { stop(); destroy(); host.replaceChildren(); },
    };
    host.octa = api;
    instances.add(api);
    setMood(base);
    draw(performance.now());
    return api;
  }

  window.anchorbaseMascot = create;
  const boot = () => document.querySelectorAll('[data-mascot]').forEach((el) => create(el));
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot); else boot();
})();
