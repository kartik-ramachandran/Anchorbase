import { P, ago, api, authHeaders, btn, confirmInline, copyText, drawer, empty, enc, encPath, field, fmtBytes, h, iconBtn, pill, plural, state, toast, toggle } from './core.js';
import { show, split, subItem } from './projects.js';
import { access, canDelete, canWrite, needsApproval } from './shell.js';

// ---------------------------------------------------------------- Storage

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
  fileInput.addEventListener('change', async () => {
    const chosen = [...fileInput.files];
    if (!chosen.length) return;
    let ok = 0;
    for (const f of chosen) {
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
    h('td', { class: 'cell' }, h('span', { class: 'file-name', title: f.path }, f.path), f.version > 1 ? h('span', { class: 'hint' }, ` v${f.version}`) : null),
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

export async function shareLink(bucket, f) {
  if (bucket.public) {
    await copyText(`${location.origin}/storage/v1/public/${enc(state.me.project.id)}/${enc(bucket.name)}/${encPath(f.path)}`, 'Public link copied.');
    return;
  }
  const r = await api('POST', P(`/buckets/${enc(bucket.name)}/sign`), { path: f.path, expiresIn: 3600 });
  if (!r.ok) { toast(r.data?.message || 'Could not make a link.'); return; }
  await copyText(r.data.url, 'Link copied. It works for one hour.');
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
