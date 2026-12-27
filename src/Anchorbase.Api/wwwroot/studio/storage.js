import { P, ago, api, authHeaders, btn, confirmInline, copyText, drawer, empty, enc, encPath, field, fmtBytes, h, iconBtn, pill, plural, seg, state, toast, toggle } from './core.js';
import { show, split, subItem } from './projects.js';
import { access, canDelete, canWrite, needsApproval } from './shell.js';

// ---------------------------------------------------------------- Storage

/** Files this large go up in parts (tus), so a dropped connection costs one part, not the whole file. */
const RESUMABLE_FROM = 6 * 1024 * 1024;
const PART = 6 * 1024 * 1024;
const UPLOADS_STORE = 'anchorbase.uploads';

export async function viewStorage(main, current) {
  const s = state.storage;
  const res = await api('GET', P('/buckets'));
  if (!current()) return;
  const buckets = res.data || [];
  const { list, content } = split(main, 'Storage', access().manage ? iconBtn('plus', 'New bucket', () => newBucketDrawer()) : null);

  if (buckets.length === 0) {
    list.append(h('div', { class: 'hint sub-empty' }, 'No buckets yet.'));
    content.append(h('div', { class: 'page' }, empty('No buckets yet',
      'Buckets hold files: photos, reports, documents. Files stay in this project\'s region and every upload is audited.',
      access().manage ? btn('New bucket', { kind: 'primary', icon: 'plus', onclick: () => newBucketDrawer() }) : null)));
    return;
  }

  if (!buckets.some((b) => b.name === s.bucket)) s.bucket = buckets[0].name;
  const bucket = buckets.find((b) => b.name === s.bucket);
  list.append(...buckets.map((b) => subItem(b.name, b.name === bucket.name, () => { s.bucket = b.name; show(); }, b.public ? 'public' : null)));

  const filesRes = await api('GET', P(`/buckets/${enc(bucket.name)}/files`));
  if (!current()) return;
  const files = filesRes.data || [];

  const fileInput = h('input', { type: 'file', multiple: true, hidden: true, 'aria-label': 'Choose files to upload' });
  const uploads = h('div', { class: 'uploads', 'aria-live': 'polite' });
  fileInput.addEventListener('change', async () => {
    const chosen = [...fileInput.files];
    fileInput.value = '';
    if (!chosen.length) return;
    let ok = 0;
    for (const f of chosen) {
      if (f.size >= RESUMABLE_FROM) {
        if (await uploadInParts(bucket, f, uploads)) ok++;
        continue;
      }
      toast(`Uploading ${f.name}…`);
      const r = await api('PUT', P(`/buckets/${enc(bucket.name)}/files/${encPath(f.name)}`), undefined,
        { body: f, type: f.type || 'application/octet-stream' });
      if (r.ok) ok++;
      else toast(`${f.name}: ${r.data?.message || 'upload failed'}`);
    }
    if (ok) toast(`Uploaded ${plural(ok, 'file')}.`);
    show();
  });

  const tbody = h('tbody', null, files.map((f) => fileRow(bucket, f)));
  if (files.length === 0) tbody.append(h('tr', null, h('td', { colspan: '5', class: 'hint empty-row' }, 'This bucket is empty. Upload a file to get started.')));

  const delBucket = h('span');
  if (access().manage) delBucket.append(btn('Delete bucket', {
    small: true, kind: 'danger', icon: 'trash', disabled: files.length > 0, title: files.length ? 'Delete its files first' : null,
    onclick: () => confirmInline(delBucket, 'Delete bucket', async () => {
      const r = await api('DELETE', P(`/buckets/${enc(bucket.name)}`));
      toast(r.ok ? `Deleted ${bucket.name}.` : r.data?.message || 'Could not delete.');
      show();
    }),
  }));

  content.append(
    h('div', { class: 'grid-toolbar' },
      h('div', { class: 'grid-title' }, h('h1', null, bucket.name), pill(bucket.public ? 'public' : 'private', bucket.public ? 'pending' : 'neutral')),
      h('span', { class: 'hint nowrap' }, `${plural(files.length, 'file')} · ${fmtBytes(bucket.bytes)} · up to ${fmtBytes(bucket.maxBytes)} each`
        + (bucket.allowedTypes.length ? ` · ${bucket.allowedTypes.join(', ')}` : '')),
      h('div', { class: 'spacer' }),
      delBucket,
      fileInput,
      canWrite(`bucket:${bucket.name}`) && !needsApproval(`bucket:${bucket.name}`)
        ? btn('Upload files', { kind: 'primary', small: true, icon: 'upload-simple', onclick: () => fileInput.click() })
        : pill('read only', 'neutral')),
    uploads,
    h('div', { class: 'grid-wrap' }, h('table', { class: 'grid files' },
      h('thead', null, h('tr', null, h('th', null, 'Name'), h('th', null, 'Size'), h('th', { class: 'hide-phone' }, 'Type'),
        h('th', { class: 'hide-phone' }, 'Updated'), h('th', null, ''))),
      tbody)));
}

export function fileRow(bucket, f) {
  const actions = h('td', { class: 'row-actions' });
  function idle() {
    const mayDelete = canDelete(`bucket:${bucket.name}`) && !needsApproval(`bucket:${bucket.name}`);
    actions.replaceChildren(...[
      iconBtn('download-simple', `Download ${f.path}`, () => download(bucket, f)),
      iconBtn('link', `Copy a link to ${f.path}`, () => shareLink(bucket, f)),
      mayDelete ? iconBtn('trash', `Delete ${f.path}`, () => confirmInline(actions, 'Delete', async () => {
        const r = await api('DELETE', P(`/buckets/${enc(bucket.name)}/files/${encPath(f.path)}`));
        toast(r.ok ? `Deleted ${f.path}.` : r.data?.message || 'Could not delete.');
        show();
      })) : null,
    ].filter(Boolean));
  }
  idle();
  return h('tr', null,
    h('td', { class: 'cell' }, thumbnail(bucket, f), h('span', { class: 'file-name', title: f.path }, f.path), f.version > 1 ? h('span', { class: 'hint' }, ` v${f.version}`) : null),
    h('td', { class: 'num nowrap' }, fmtBytes(f.size)),
    h('td', { class: 'hide-phone hint cell' }, f.contentType),
    h('td', { class: 'hide-phone hint nowrap', title: `by ${f.updatedBy}` }, ago(f.updatedAt)),
    actions);
}

export async function download(bucket, f) {
  const res = await fetch(P(`/buckets/${enc(bucket.name)}/files/${encPath(f.path)}`), { headers: authHeaders() });
  if (!res.ok) { toast('Could not download.'); return; }
  const url = URL.createObjectURL(await res.blob());
  const a = h('a', { href: url, download: f.path.split('/').pop() });
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
}

/** Images that can be resized on download (SVG is drawn, not resized). */
const isImage = (f) => f.contentType.startsWith('image/') && f.contentType !== 'image/svg+xml';

/** A small preview, made by the server's image transformations, fetched once the row is on screen. */
function thumbnail(bucket, f) {
  if (!isImage(f)) return h('span', { class: 'file-thumb', 'aria-hidden': 'true' });
  const img = h('img', { class: 'file-thumb', alt: '', width: '28', height: '28', decoding: 'async' });
  const load = async () => {
    const res = await fetch(P(`/buckets/${enc(bucket.name)}/files/${encPath(f.path)}?width=56&height=56&resize=cover&format=webp`), { headers: authHeaders() }).catch(() => null);
    if (!res?.ok) { img.replaceWith(h('span', { class: 'file-thumb', 'aria-hidden': 'true' })); return; }
    const url = URL.createObjectURL(await res.blob());
    img.addEventListener('load', () => URL.revokeObjectURL(url), { once: true });
    img.src = url;
  };
  if ('IntersectionObserver' in window) {
    const seen = new IntersectionObserver((entries) => {
      if (entries.some((e) => e.isIntersecting)) { seen.disconnect(); load(); }
    });
    seen.observe(img);
  } else load();
  return img;
}

/** A link to a file: public, or signed for a while; for images, optionally resized. */
export function shareLink(bucket, f) {
  drawer('Share a link', f.path, ({ body, foot, close }) => {
    let seconds = 3600;
    let resize = false;
    let mode = 'cover';
    let format = 'origin';
    const width = h('input', { id: 's-width', type: 'number', min: '1', max: '2500', placeholder: 'e.g. 800' });
    const height = h('input', { id: 's-height', type: 'number', min: '1', max: '2500', placeholder: 'optional' });
    const quality = h('input', { id: 's-quality', type: 'number', min: '20', max: '100', value: '80' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const options = h('div', { hidden: true },
      h('div', { class: 'inline-fields' },
        field('Width (px)', width, null, 's-width'),
        field('Height (px)', height, null, 's-height'),
        field('Quality', quality, '20 to 100', 's-quality')),
      h('div', { class: 'group' }, h('div', { class: 'field-label' }, 'Fit'),
        seg([{ value: 'cover', label: 'Cover' }, { value: 'contain', label: 'Contain' }, { value: 'fill', label: 'Fill' }], mode, (v) => { mode = v; }, 'How the image fits the size')),
      h('div', { class: 'group' }, h('div', { class: 'field-label' }, 'Format'),
        seg([{ value: 'origin', label: 'As uploaded' }, { value: 'webp', label: 'WebP' }, { value: 'png', label: 'PNG' }, { value: 'jpeg', label: 'JPEG' }], format, (v) => { format = v; }, 'Image format')));

    function transform() {
      if (!resize) return null;
      const t = { resize: mode, format, quality: Number(quality.value) || 80 };
      if (width.value) t.width = Number(width.value);
      if (height.value) t.height = Number(height.value);
      return t;
    }

    const submit = btn('Copy link', {
      kind: 'primary', icon: 'copy',
      onclick: async () => {
        error.textContent = '';
        const t = transform();
        if (bucket.public) {
          const base = `${location.origin}/storage/v1/${t ? 'render/image/public' : 'public'}/${enc(state.me.project.id)}/${enc(bucket.name)}/${encPath(f.path)}`;
          const query = t ? '?' + new URLSearchParams(Object.entries(t).map(([k, v]) => [k, String(v)])).toString() : '';
          await copyText(base + query, 'Public link copied.');
          close();
          return;
        }
        submit.disabled = true;
        const r = await api('POST', P(`/buckets/${enc(bucket.name)}/sign`), { path: f.path, expiresIn: seconds, transform: t });
        submit.disabled = false;
        if (!r.ok) { error.textContent = r.data?.message || 'Could not make a link.'; return; }
        await copyText(r.data.url, `Link copied. It works until ${new Date(r.data.expiresAt + (r.data.expiresAt.endsWith('Z') ? '' : 'Z')).toLocaleString()}.`);
        close();
      },
    });

    body.append(
      bucket.public
        ? h('p', { class: 'hint group' }, 'This bucket is public: anyone with the link can download the file, and the link does not expire.')
        : h('div', { class: 'group' }, h('div', { class: 'field-label' }, 'Link works for'),
          seg([{ value: 3600, label: '1 hour' }, { value: 86400, label: '1 day' }, { value: 604800, label: '7 days' }], seconds, (v) => { seconds = v; }, 'How long the link works')),
      isImage(f) ? h('div', { class: 'group' }, toggle('Resize the image', false, (v) => { resize = v; options.hidden = !v; },
        'The link gives the image at this size and format. The original stays as it is.')) : null,
      isImage(f) ? options : null,
      error);
    foot.append(btn('Cancel', { onclick: close }), submit);
  });
}

// ---------------------------------------------------------------- Resumable uploads (tus)

function remembered() {
  try { return JSON.parse(localStorage.getItem(UPLOADS_STORE) || '{}'); } catch { return {}; }
}

function remember(key, url) {
  try {
    const all = remembered();
    if (url) all[key] = url; else delete all[key];
    localStorage.setItem(UPLOADS_STORE, JSON.stringify(all));
  } catch { /* Private windows may refuse; the upload still works, it just cannot pick up after a reload. */ }
}

const b64 = (text) => btoa(String.fromCharCode(...new TextEncoder().encode(text)));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const tusHeaders = (extra) => ({ ...authHeaders(), 'Tus-Resumable': '1.0.0', ...extra });

class UploadError extends Error {
  constructor(message, retry) { super(message); this.retry = retry; }
}

async function messageOf(res) {
  try { return (await res.json()).message || `Upload failed (${res.status}).`; } catch { return `Upload failed (${res.status}).`; }
}

/** Where the server has the upload up to, or null when it no longer has it. */
async function offsetOf(url) {
  const res = await fetch(url, { method: 'HEAD', headers: tusHeaders(), cache: 'no-store' });
  if (res.ok) return Number(res.headers.get('Upload-Offset'));
  if (res.status === 404 || res.status === 410) return null;
  throw new UploadError(`The server answered ${res.status}.`, true);
}

/** Sends one part with XMLHttpRequest, for upload progress. Resolves with the new offset. */
function sendPart(url, file, offset, onProgress, control) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    control.xhr = xhr;
    xhr.open('PATCH', url);
    for (const [k, v] of Object.entries(tusHeaders({ 'Upload-Offset': String(offset), 'Content-Type': 'application/offset+octet-stream' }))) xhr.setRequestHeader(k, v);
    xhr.upload.onprogress = (e) => onProgress(offset + e.loaded);
    xhr.onload = () => {
      if (xhr.status === 204) { resolve(Number(xhr.getResponseHeader('Upload-Offset'))); return; }
      let message = `Upload failed (${xhr.status}).`;
      try { message = JSON.parse(xhr.responseText).message || message; } catch { /* not JSON */ }
      // Another request still finishing, or a server error: ask where it got to and go on.
      reject(new UploadError(message, xhr.status === 409 || xhr.status === 423 || xhr.status >= 500));
    };
    xhr.onerror = () => reject(new UploadError('The connection dropped.', true));
    xhr.onabort = () => reject(new UploadError('Cancelled.', false));
    xhr.send(file.slice(offset, offset + PART));
  });
}

/**
 * Uploads a large file in parts with tus, showing progress. A dropped connection is retried from where the server got
 * to; choosing the same file again (even after a reload) picks up an unfinished upload. Resolves true when done.
 */
async function uploadInParts(bucket, file, list) {
  const control = { cancelled: false, xhr: null, url: null };
  const key = [state.me.project.id, bucket.name, file.name, file.size, file.lastModified].join('|');
  const bar = h('progress', { max: String(file.size), value: '0', 'aria-label': `Uploading ${file.name}` });
  const status = h('span', { class: 'hint nowrap' }, 'Starting…');
  const item = h('div', { class: 'upload-item' },
    h('span', { class: 'file-name', title: file.name }, file.name), bar, status,
    iconBtn('x', `Cancel uploading ${file.name}`, async () => {
      control.cancelled = true;
      control.xhr?.abort();
      if (control.url) await fetch(control.url, { method: 'DELETE', headers: tusHeaders() }).catch(() => null);
      remember(key, null);
    }));
  list.append(item);
  const progress = (at) => {
    bar.value = at;
    status.textContent = `${Math.floor((at / file.size) * 100)}% of ${fmtBytes(file.size)}`;
  };

  try {
    let offset = null;
    control.url = remembered()[key] || null;
    if (control.url) offset = await offsetOf(control.url).catch(() => null);
    if (offset == null) {
      const res = await fetch(P('/storage/upload/resumable'), {
        method: 'POST',
        headers: tusHeaders({
          'Upload-Length': String(file.size),
          'Upload-Metadata': [['bucketName', bucket.name], ['objectName', file.name], ['contentType', file.type || 'application/octet-stream']]
            .map(([k, v]) => `${k} ${b64(v)}`).join(','),
        }),
      });
      if (res.status !== 201) throw new UploadError(await messageOf(res), false);
      control.url = new URL(res.headers.get('Location'), location.origin).pathname;
      remember(key, control.url);
      offset = 0;
    } else if (offset > 0) toast(`Picking up ${file.name} at ${fmtBytes(offset)}.`);

    let failures = 0;
    progress(offset);
    while (offset < file.size) {
      try {
        offset = await sendPart(control.url, file, offset, progress, control);
        failures = 0;
        progress(offset);
      } catch (e) {
        if (control.cancelled || !e.retry) throw e;
        failures++;
        // Kept (retry), so choosing the file again carries on.
        if (failures > 8) throw new UploadError('The connection keeps dropping. Choose the file again later to pick up where it stopped.', true);
        status.textContent = `Connection lost. Trying again (${failures})…`;
        await sleep(Math.min(1000 * 2 ** (failures - 1), 15000));
        const now = await offsetOf(control.url).catch(() => offset);
        if (now == null) { remember(key, null); throw new UploadError('This upload has expired. Choose the file again to start over.', false); }
        offset = now;
      }
    }
    remember(key, null);
    item.remove();
    return true;
  } catch (e) {
    item.remove();
    if (!control.cancelled) {
      if (!e.retry) remember(key, null);
      toast(`${file.name}: ${e.message}`);
    } else toast(`Cancelled ${file.name}.`);
    return false;
  }
}

export function newBucketDrawer() {
  drawer('New bucket', 'A bucket is a folder of files with its own access rules.', ({ body, foot, close }) => {
    const name = h('input', { id: 'b-name', type: 'text', placeholder: 'e.g. site-photos' });
    let isPublic = false;
    const max = h('input', { id: 'b-max', type: 'text', inputmode: 'numeric', value: '50' });
    const types = h('input', { id: 'b-types', type: 'text', placeholder: 'e.g. image/*, application/pdf (optional)' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const submit = btn('Create bucket', {
      kind: 'primary',
      onclick: async () => {
        const mb = Number(max.value);
        if (!name.value.trim()) { error.textContent = 'Name the bucket.'; name.focus(); return; }
        if (!(mb > 0)) { error.textContent = 'Set a size limit in MB.'; return; }
        submit.disabled = true;
        const r = await api('POST', P('/buckets'), {
          name: name.value.trim(), public: isPublic, maxBytes: Math.round(mb * 1024 * 1024),
          allowedTypes: types.value.split(',').map((t) => t.trim()).filter(Boolean),
        });
        submit.disabled = false;
        if (!r.ok) { error.textContent = r.data?.message || 'Could not create the bucket.'; return; }
        toast(`Created ${r.data.name}.`);
        state.storage.bucket = r.data.name;
        close();
        show();
      },
    });
    body.append(
      field('Name', name, 'Lowercase letters, digits and dashes.', 'b-name'),
      h('div', { class: 'group' }, toggle('Public bucket', false, (v) => { isPublic = v; },
        'Anyone with a file\'s link can download it. Leave off for anything private; you can still share signed links that expire.')),
      field('Largest file (MB)', max, null, 'b-max'),
      field('Allowed file types', types, 'Leave empty to allow any type.', 'b-types'),
      error);
    foot.append(btn('Cancel', { onclick: close }), submit);
  });
}
