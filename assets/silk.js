// The moving silk behind the website, the sign-in pages and the project overview. One small WebGL shader, drawn at
// low resolution and stretched, at most 30 times a second, and only while it can be seen. People who ask for less
// motion get a still picture. Without WebGL the canvas stays empty and the CSS gradient behind it shows instead.
(() => {
  'use strict';

  const VERTEX = 'attribute vec2 p;void main(){gl_Position=vec4(p,0.,1.);}';
  const FRAGMENT = `
precision highp float;
uniform vec2 size; uniform float time; uniform vec2 pointer; uniform float light;

// How far the cloth stands off the page at a point: long folds, bent by slower ones, with fine pleats on top.
float cloth(vec2 p) {
  p += pointer * .16;
  for (int i = 1; i < 5; i++) {
    float f = float(i);
    p.x += .58 / f * sin(f * 1.05 * p.y + time * .20 + f * 1.9);
    p.y += .40 / f * cos(f * .95 * p.x - time * .16 + f * .7);
  }
  float fold = p.x * 2.5 + p.y * .75;
  return sin(fold) * .5 + sin(fold * 2.1 + p.y * 1.3 + time * .12) * .16 + sin(fold * 4.6 - p.y * 1.7) * .05;
}

void main() {
  vec2 p = (gl_FragCoord.xy - .5 * size) / min(size.y, size.x) * 1.5;
  p = mat2(.80, -.60, .60, .80) * p;
  float e = .006, h = cloth(p);
  vec3 n = normalize(vec3(h - cloth(p + vec2(e, 0.)), h - cloth(p + vec2(0., e)), e * 2.6));
  vec3 lamp = normalize(vec3(-.62, .58, .42));
  float lit = max(dot(n, lamp), 0.);
  float shine = max(dot(n, normalize(lamp + vec3(0., 0., 1.))), 0.);
  float edge = pow(1. - max(n.z, 0.), 2.);

  vec3 night = mix(vec3(.022, .066, .046), vec3(.055, .235, .150), smoothstep(.0, .55, lit));
  night = mix(night, vec3(.26, .62, .40), smoothstep(.42, .96, lit));
  night += vec3(.82, 1., .31) * pow(shine, 16.) * .36 + vec3(.95, 1., .86) * pow(shine, 90.) * .6;
  night += vec3(.10, .45, .30) * edge * .16;

  vec3 day = mix(vec3(.66, .82, .69), vec3(.84, .92, .83), smoothstep(.0, .55, lit));
  day = mix(day, vec3(.95, .99, .89), smoothstep(.45, 1., lit));
  day += vec3(.97, 1., .88) * pow(shine, 60.) * .4;
  day -= vec3(.10, .05, .09) * edge * .5;

  // A little grain, so the dark folds do not band.
  float grain = fract(sin(dot(gl_FragCoord.xy, vec2(12.9898, 78.233))) * 43758.5453) - .5;
  gl_FragColor = vec4(mix(night, day, light) + grain * .016, 1.);
}`;

  const still = window.matchMedia('(prefers-reduced-motion: reduce)');
  const mouse = { x: 0, y: 0 };
  window.addEventListener('pointermove', (e) => {
    mouse.x = (e.clientX / window.innerWidth) * 2 - 1;
    mouse.y = 1 - (e.clientY / window.innerHeight) * 2;
  }, { passive: true });

  function compile(gl) {
    const program = gl.createProgram();
    for (const [type, source] of [[gl.VERTEX_SHADER, VERTEX], [gl.FRAGMENT_SHADER, FRAGMENT]]) {
      const shader = gl.createShader(type);
      gl.shaderSource(shader, source);
      gl.compileShader(shader);
      gl.attachShader(program, shader);
    }
    gl.linkProgram(program);
    return gl.getProgramParameter(program, gl.LINK_STATUS) ? program : null;
  }

  /** Starts the silk on a canvas. It stops by itself once the canvas leaves the page. */
  window.anchorbaseSilk = (canvas) => {
    const gl = canvas.getContext('webgl', { alpha: false, antialias: false, powerPreference: 'low-power' });
    const program = gl && compile(gl);
    if (!program) return canvas;

    gl.useProgram(program);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
    const corner = gl.getAttribLocation(program, 'p');
    gl.enableVertexAttribArray(corner);
    gl.vertexAttribPointer(corner, 2, gl.FLOAT, false, 0, 0);
    const at = (name) => gl.getUniformLocation(program, name);
    const size = at('size'), time = at('time'), pointer = at('pointer'), light = at('light');

    const eased = { x: 0, y: 0 };
    let last = 0, seen = true, attached = false, queued = false;

    function draw(now) {
      const box = canvas.getBoundingClientRect();
      if (!box.width) return;
      const scale = Math.min(1, 960 / box.width);
      const w = Math.max(1, Math.round(box.width * scale));
      const tall = Math.max(1, Math.round(box.height * scale));
      if (canvas.width !== w || canvas.height !== tall) { canvas.width = w; canvas.height = tall; gl.viewport(0, 0, w, tall); }
      eased.x += (mouse.x - eased.x) * .04;
      eased.y += (mouse.y - eased.y) * .04;
      gl.uniform2f(size, w, tall);
      // Sways back and forth around the moment the folds catch the most light, rather than drifting on for ever.
      gl.uniform1f(time, 72 + 6 * Math.sin(now / 13000));
      gl.uniform2f(pointer, eased.x, eased.y);
      gl.uniform1f(light, document.documentElement.dataset.theme === 'light' ? 1 : 0);
      gl.drawArrays(gl.TRIANGLES, 0, 3);
    }

    function tick(now) {
      queued = false;
      if (attached && !canvas.isConnected) {
        themeWatch.disconnect(); sizeWatch.disconnect(); sightWatch.disconnect();
        gl.getExtension('WEBGL_lose_context')?.loseContext();
        return;
      }
      attached = attached || canvas.isConnected;
      if (now - last >= 32) { last = now; draw(still.matches ? 0 : now); }
      if (seen && !still.matches) queue();
    }
    function queue() { if (!queued) { queued = true; requestAnimationFrame(tick); } }

    const themeWatch = new MutationObserver(() => { last = 0; queue(); });
    themeWatch.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
    const sizeWatch = new ResizeObserver(() => { last = 0; queue(); });
    sizeWatch.observe(canvas);
    const sightWatch = new IntersectionObserver(([entry]) => { seen = entry.isIntersecting; if (seen || !canvas.isConnected) queue(); });
    sightWatch.observe(canvas);
    queue();
    return canvas;
  };

  document.addEventListener('DOMContentLoaded', () => document.querySelectorAll('canvas[data-silk]').forEach(window.anchorbaseSilk));
})();
