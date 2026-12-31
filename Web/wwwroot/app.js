'use strict';

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------
const $ = (id) => document.getElementById(id);

/** Creates an element; strings become text (never HTML). */
function el(tag, attrs, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === 'class') node.className = v;
    else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
    else node.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat()) {
    if (c === null || c === undefined || c === false) continue;
    node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return node;
}

async function api(path, options = {}) {
  const opts = { ...options, headers: { ...(options.headers || {}) } };
  if (opts.method && opts.method !== 'GET') opts.headers['X-UNV-Request'] = '1';
  if (opts.json !== undefined) {
    opts.headers['Content-Type'] = 'application/json';
    opts.body = JSON.stringify(opts.json);
    delete opts.json;
  }
  const res = await fetch('api' + path, opts);
  let body = null;
  const text = await res.text();
  if (text) { try { body = JSON.parse(text); } catch { body = { error: text }; } }
  if (!res.ok) {
    if (res.status === 403) showDenied();
    const msg = (body && (body.error || body.detail || body.title)) || `${res.status} ${res.statusText}`;
    throw new Error(msg);
  }
  return body;
}

const fmtDate = (s) => s ? new Date(s).toLocaleString('tr-TR', { dateStyle: 'short', timeStyle: 'medium' }) : '';
function fmtDuration(from, to) {
  if (!from) return '';
  const ms = (to ? new Date(to) : new Date()) - new Date(from);
  const s = Math.max(0, Math.round(ms / 1000));
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
  return h ? `${h} sa ${m} dk` : m ? `${m} dk ${sec} sn` : `${sec} sn`;
}

// Document statuses as reported by the migration (CSV "Status" column).
const STATUS = {
  Converted:        { tr: 'Dönüştürüldü', cls: 'ok' },
  AlreadyConverted: { tr: "UNX'e geçmiş", cls: 'ok' },
  WouldConvert:     { tr: "Hâlâ UNV'de", cls: 'warn' },
  Unverified:       { tr: 'Doğrulanamadı', cls: 'warn' },
  OtherSource:      { tr: "Excel'de olmayan kaynak", cls: 'info' },
  NoMatch:          { tr: 'Eşleşme yok', cls: 'info' },
  NotPersisted:     { tr: 'Kalıcı olmadı', cls: 'err' },
  Failed:           { tr: 'Başarısız', cls: 'err' },
  Error:            { tr: 'Okunamadı', cls: 'err' },
};
const STATUS_ORDER = ['Converted', 'AlreadyConverted', 'WouldConvert', 'Unverified', 'NotPersisted', 'Failed', 'Error', 'OtherSource', 'NoMatch'];
const statusInfo = (s) => STATUS[s] || { tr: s, cls: 'info' };
const statusBadge = (s) => el('span', { class: 'st st-' + statusInfo(s).cls }, statusInfo(s).tr);

const JOB_STATUS = {
  Running:     { tr: 'Çalışıyor', cls: 'warn' },
  Completed:   { tr: 'Tamamlandı', cls: 'ok' },
  Stopped:     { tr: 'Durduruldu', cls: 'warn' },
  Failed:      { tr: 'Hata ile bitti', cls: 'err' },
  Interrupted: { tr: 'Yarıda kesildi', cls: 'err' },
};
const jobBadge = (s) => el('span', { class: 'st st-' + (JOB_STATUS[s] || { cls: 'info' }).cls }, (JOB_STATUS[s] || { tr: s }).tr);
const modeBadge = (dry) => el('span', { class: 'badge ' + (dry ? 'badge-dry' : 'badge-convert') }, dry ? 'Kontrol' : 'Dönüştürme');

/** extra: [{ n, label, cls, onclick }] shown after the status tiles (only when n > 0). */
function tiles(container, counts, total, extra = []) {
  container.replaceChildren();
  if (total !== undefined && total !== null) {
    container.append(el('div', { class: 'tile t-info' }, el('div', { class: 'n' }, total), el('div', { class: 'l' }, 'Taranan rapor')));
  }
  const keys = STATUS_ORDER.filter((k) => counts[k]).concat(Object.keys(counts).filter((k) => !STATUS_ORDER.includes(k)));
  for (const k of keys) {
    container.append(el('div', { class: 'tile t-' + statusInfo(k).cls }, el('div', { class: 'n' }, counts[k]), el('div', { class: 'l' }, statusInfo(k).tr)));
  }
  for (const x of extra.filter((x) => x.n > 0)) {
    container.append(el('div', { class: 'tile t-' + x.cls + (x.onclick ? ' tile-link' : ''), onclick: x.onclick, title: x.title },
      el('div', { class: 'n' }, x.n), el('div', { class: 'l' }, x.label)));
  }
}

function confirmDialog({ title, body, okText, danger, typeWord }) {
  return new Promise((resolve) => {
    const dlg = $('confirmDialog');
    $('confirmTitle').textContent = title;
    $('confirmBody').replaceChildren(...[].concat(body));
    const ok = $('confirmOk');
    ok.textContent = okText || 'Onayla';
    ok.className = 'btn ' + (danger ? 'btn-convert' : 'btn-primary');
    const typeRow = $('confirmTypeRow');
    const typeInput = $('confirmType');
    typeRow.classList.toggle('hidden', !typeWord);
    typeInput.value = '';
    ok.disabled = !!typeWord;
    typeInput.oninput = () => { ok.disabled = typeInput.value.trim().toLocaleUpperCase('tr-TR') !== typeWord; };
    dlg.onclose = () => resolve(dlg.returnValue === 'ok');
    dlg.returnValue = '';
    dlg.showModal();
    if (typeWord) typeInput.focus();
  });
}

// ---------------------------------------------------------------------------
// State, navigation
// ---------------------------------------------------------------------------
const state = { me: null, env: null, folders: new Map(), lastRun: null, currentTab: 'run', mapping: null, mappingVersions: [], running: null, logSeq: 0, lastJobId: null };
const envParam = () => `env=${encodeURIComponent(state.env || '')}`;

function showTab(name) {
  state.currentTab = name;
  for (const b of document.querySelectorAll('#tabs button')) b.classList.toggle('active', b.dataset.tab === name);
  for (const s of document.querySelectorAll('.tab')) s.classList.toggle('hidden', s.id !== 'tab-' + name);
  if (name === 'history') loadHistory();
  if (name === 'mapping') loadMapping();
  if (name === 'run') loadRunMapping();
  if (name === 'live') pollLive();
}
for (const b of document.querySelectorAll('#tabs button')) b.addEventListener('click', () => showTab(b.dataset.tab));

function showDenied(text) {
  $('denied').classList.remove('hidden');
  $('deniedText').textContent = text || 'Bu uygulamayı kullanmak için yetkili AD grubunda olmanız gerekir. Sistem yöneticinizle görüşün.';
  document.querySelectorAll('.tab').forEach((s) => s.classList.add('hidden'));
  $('tabs').classList.add('hidden');
}

// ---------------------------------------------------------------------------
// Run tab
// ---------------------------------------------------------------------------
function renderFolderChips() {
  const box = $('folderChips');
  box.replaceChildren();
  for (const [id, name] of state.folders) {
    box.append(el('span', { class: 'chip' }, name, el('span', { class: 'id' }, `#${id}`),
      el('button', { title: 'Kaldır', onclick: () => { state.folders.delete(id); renderFolderChips(); } }, '×')));
  }
  if (state.folders.size === 0) box.append(el('span', { class: 'muted small' }, 'Henüz klasör seçilmedi.'));
  $('folderClearBtn').classList.toggle('hidden', state.folders.size === 0);
  $('folderClearBtn').textContent = `Tümünü temizle (${state.folders.size})`;
  renderRestore();
}

/** Offers the folders of the last started job again, e.g. for a check after a conversion. */
function renderRestore() {
  const box = $('folderRestore');
  const last = state.lastRun;
  const show = last && last.env === state.env && state.folders.size === 0 && last.folders.size > 0;
  box.classList.toggle('hidden', !show);
  if (!show) return;
  const names = [...last.folders.values()];
  box.replaceChildren('Son başlatılan işin klasörleri: ', names.slice(0, 5).join(', ') + (names.length > 5 ? ` ve ${names.length - 5} klasör daha` : ''), ' · ',
    el('a', { href: '#', onclick: (e) => { e.preventDefault(); for (const [id, n] of last.folders) state.folders.set(id, n); renderFolderChips(); } }, 'Geri yükle'));
}

function setFolderMsg(text, cls) {
  const msg = $('folderMsg');
  msg.textContent = text;
  msg.className = 'field-msg' + (cls ? ' ' + cls : '');
}

/** Adds one or many folder IDs. Any text works: 1234, "6789"; 4321 or one per line. */
async function addFolders(text) {
  const ids = [...new Set((text.match(/[0-9]+/g) || []).map(Number).filter((n) => n > 0))];
  if (ids.length === 0) { setFolderMsg('Klasör ID bulunamadı. Sayıları virgül, boşluk veya satır ile ayırın.', 'err'); return; }
  const already = ids.filter((id) => state.folders.has(id));
  const toCheck = ids.filter((id) => !state.folders.has(id));
  if (toCheck.length === 0) { setFolderMsg(`Hepsi zaten seçili (${already.length}).`); return; }

  setFolderMsg(`${toCheck.length} klasör kontrol ediliyor…`);
  $('folderAddBtn').disabled = true;
  try {
    const r = await api(`/folders/lookup?${envParam()}&ids=${toCheck.join(',')}`);
    for (const f of r.found) state.folders.set(f.id, f.name);
    renderFolderChips();
    const parts = [`${r.found.length} klasör eklendi.`];
    if (already.length) parts.push(`Zaten seçili: ${already.length}.`);
    if (r.missing.length) parts.push(`Bulunamadı ya da servis hesabı göremiyor: ${r.missing.join(', ')}`);
    setFolderMsg(parts.join(' '), r.missing.length ? 'err' : 'ok');
    // Keep only the IDs that were not found, so they can be corrected.
    $('folderIdInput').value = r.missing.join(', ');
  } catch (e) {
    setFolderMsg(e.message, 'err');
  } finally {
    $('folderAddBtn').disabled = false;
  }
}

function addKnownFolder(id, name) {
  if (state.folders.has(id)) { setFolderMsg('Bu klasör zaten seçili.'); return; }
  state.folders.set(id, name);
  renderFolderChips();
  setFolderMsg(`Eklendi: ${name}`, 'ok');
}

$('folderAddBtn').addEventListener('click', () => addFolders($('folderIdInput').value));
$('folderIdInput').addEventListener('keydown', (e) => {
  if (e.key === 'Enter' && (e.ctrlKey || !e.shiftKey && !$('folderIdInput').value.includes('\n'))) { e.preventDefault(); $('folderAddBtn').click(); }
});
$('folderClearBtn').addEventListener('click', () => { state.folders.clear(); renderFolderChips(); setFolderMsg(''); });

// Environment
function renderEnvironments() {
  const envs = state.me.environments;
  const sel = $('envSelect');
  sel.replaceChildren(...envs.map((e) => el('option', { value: e.name }, e.name)));
  sel.disabled = envs.length < 2;
  state.env = envs.length ? envs[0].name : null;
  try { const saved = localStorage.getItem('unv.env'); if (envs.some((e) => e.name === saved)) state.env = saved; } catch { /* storage unavailable */ }
  sel.value = state.env;
  showEnvHost();
}
function showEnvHost() {
  const e = state.me.environments.find((x) => x.name === state.env);
  $('envHost').textContent = e && e.host ? `CMS: ${e.host}` : '';
}
$('envSelect').addEventListener('change', async () => {
  const next = $('envSelect').value;
  if (state.folders.size > 0) {
    const ok = await confirmDialog({
      title: 'Ortamı değiştir',
      body: el('p', {}, `Klasör ID'leri ortama özeldir. "${next}" ortamına geçince seçili ${state.folders.size} klasör temizlenecek.`),
      okText: 'Evet, değiştir',
    });
    if (!ok) { $('envSelect').value = state.env; return; }
  }
  state.env = next;
  try { localStorage.setItem('unv.env', next); } catch { /* storage unavailable */ }
  state.folders.clear();
  renderFolderChips();
  setFolderMsg('');
  $('tree').replaceChildren();
  if (!$('treePanel').classList.contains('hidden')) loadTreeLevel($('tree'), state.me.rootFolderId);
  showEnvHost();
});

// Folder tree, loaded one level at a time.
$('treeToggleBtn').addEventListener('click', () => {
  const panel = $('treePanel');
  panel.classList.toggle('hidden');
  if (!panel.classList.contains('hidden') && !$('tree').hasChildNodes()) {
    loadTreeLevel($('tree'), state.me.rootFolderId);
  }
});

async function loadTreeLevel(ul, parentId) {
  ul.replaceChildren(el('li', { class: 'state' }, 'Yükleniyor…'));
  try {
    const folders = await api(`/folders?${envParam()}&parent=${parentId}`);
    ul.replaceChildren();
    if (folders.length === 0) ul.append(el('li', { class: 'state' }, 'Alt klasör yok'));
    for (const f of folders) {
      const children = el('ul', { class: 'hidden' });
      const twisty = el('span', { class: 'twisty' }, '▸');
      const toggle = () => {
        const open = children.classList.toggle('hidden') === false;
        twisty.textContent = open ? '▾' : '▸';
        if (open && !children.hasChildNodes()) loadTreeLevel(children, f.id);
      };
      twisty.addEventListener('click', toggle);
      ul.append(el('li', {},
        el('div', { class: 'node' }, twisty,
          el('span', { class: 'name', onclick: toggle }, f.name),
          el('span', { class: 'fid' }, `#${f.id}`),
          el('button', { class: 'btn add', onclick: () => addKnownFolder(f.id, f.name) }, 'Ekle')),
        children));
    }
  } catch (e) {
    ul.replaceChildren(el('li', { class: 'state' }, `Klasörler okunamadı: ${e.message}`));
  }
}

function selectedMode() { return document.querySelector('input[name=mode]:checked').value; }
for (const r of document.querySelectorAll('input[name=mode]')) {
  r.addEventListener('change', () => {
    const convert = selectedMode() === 'convert';
    $('verifyRow').classList.toggle('hidden', !convert);
    $('startBtn').textContent = convert ? 'Dönüştürmeyi başlat' : 'Kontrolü başlat';
    $('startBtn').className = 'btn btn-lg ' + (convert ? 'btn-convert' : 'btn-primary');
  });
}

const mappingLabel = (v, activeVersion) =>
  `${v.originalName} · ${fmtDate(v.uploadedAt)} · ${v.rows} satır · ${v.uploadedBy}${v.version === activeVersion ? ' (etkin)' : ''}`;

async function loadRunMapping() {
  const sel = $('mappingSelect');
  const box = $('runMapping');
  try {
    const m = await api('/mapping');
    state.mapping = m.current;
    const active = m.current ? m.current.version : null;
    // Newest first; older data may lack the active version in history, so add it.
    const versions = [...m.history];
    if (m.current && !versions.some((v) => v.version === active)) versions.unshift(m.current);
    state.mappingVersions = versions;
    const previous = sel.value;
    sel.replaceChildren(...versions.map((v) => el('option', { value: v.version }, mappingLabel(v, active))));
    sel.classList.toggle('hidden', versions.length === 0);
    if (versions.length === 0) {
      box.replaceChildren(el('span', { class: 'field-msg err' }, 'Eşleme dosyası yok. '), el('a', { href: '#', onclick: (e) => { e.preventDefault(); showTab('mapping'); } }, 'Eşleme dosyası yükleyin'));
      return;
    }
    sel.value = versions.some((v) => v.version === previous) ? previous : (active || versions[0].version);
    showMappingHint();
  } catch (e) {
    box.textContent = e.message;
  }
}
function selectedMapping() { return state.mappingVersions.find((v) => v.version === $('mappingSelect').value) || null; }
function showMappingHint() {
  const v = selectedMapping();
  const active = state.mapping && v && v.version === state.mapping.version;
  $('runMapping').replaceChildren(active
    ? 'Etkin sürüm seçili. Bu çalıştırma için başka bir sürüm seçebilirsiniz; etkin sürüm değişmez.'
    : el('span', { class: 'field-msg' }, 'Etkin olmayan bir sürüm seçili; yalnızca bu çalıştırmada kullanılacak.'));
}
$('mappingSelect').addEventListener('change', showMappingHint);

$('startBtn').addEventListener('click', async () => {
  const msg = $('startMsg');
  msg.textContent = '';
  msg.className = 'field-msg';
  if (state.folders.size === 0) { msg.textContent = 'En az bir klasör seçin.'; msg.className = 'field-msg err'; return; }
  const mapping = selectedMapping();
  if (!mapping) { msg.textContent = 'Önce eşleme dosyası yükleyin.'; msg.className = 'field-msg err'; return; }

  const dry = selectedMode() === 'dry';
  const verify = !dry && $('verifyAfterSave').checked;
  const names = [...state.folders].map(([id, n]) => `${n} (#${id})`);
  const folderList = el('ul', {}, names.slice(0, 15).map((t) => el('li', {}, t)),
    names.length > 15 ? el('li', { class: 'muted' }, `ve ${names.length - 15} klasör daha`) : null);
  const facts = el('dl', { class: 'kv' },
    el('dt', {}, 'Ortam'), el('dd', {}, state.env),
    el('dt', {}, 'Eşleme'), el('dd', {}, mappingLabel(mapping, state.mapping && state.mapping.version)),
    verify ? [el('dt', {}, 'Doğrulama'), el('dd', {}, 'Kaydettikten sonra yeniden okunacak')] : null);
  const body = dry
    ? [el('p', {}, `Şu ${names.length} klasörde kontrol (DryRun) başlatılacak. Hiçbir rapor değişmez.`), folderList, facts]
    : [el('div', { class: 'notice notice-err' }, el('strong', {}, 'Raporlar değiştirilecek. '),
         'Eşleşen raporların veri kaynağı UNX olarak kaydedilir. Bu uygulama yedek almaz; başlamadan önce klasörün yedeğini (ör. LCMBIAR) aldığınızdan emin olun.'),
       el('p', {}, `${names.length} klasör:`), folderList, facts,
       el('p', {}, el('strong', {}, 'Dönüştürmeyi başlatmak istiyor musunuz?'))];
  const ok = await confirmDialog({
    title: dry ? 'Kontrolü başlat' : 'Dönüştürmeyi başlat',
    body, okText: dry ? 'Başlat' : 'Evet, dönüştür', danger: !dry,
  });
  if (!ok) return;

  try {
    await api('/jobs', { method: 'POST', json: { dryRun: dry, verifyAfterSave: verify, folderIds: [...state.folders.keys()], environment: state.env, mappingVersion: mapping.version } });
    // A new run starts with an empty selection; the folders can be restored with one click.
    state.lastRun = { env: state.env, folders: new Map(state.folders) };
    state.folders.clear();
    renderFolderChips();
    setFolderMsg('');
    state.logSeq = 0;
    $('logBox').replaceChildren();
    showTab('live');
  } catch (e) {
    msg.textContent = e.message;
    msg.className = 'field-msg err';
  }
});

// ---------------------------------------------------------------------------
// Live tab and status pill
// ---------------------------------------------------------------------------
let liveTimer = null;
let currentJobId = null;
let finalShownId = null; // finished job whose final state is on screen

function appendLog(lines) {
  const box = $('logBox');
  const problemsOnly = $('logProblems').checked;
  const frag = document.createDocumentFragment();
  for (const l of lines) {
    const line = el('div', { class: 'l-' + l.level, 'data-level': l.level },
      el('span', { class: 't' }, new Date(l.time).toLocaleTimeString('tr-TR') + ' '), l.text);
    if (problemsOnly && l.level !== 'WARN' && l.level !== 'ERROR') line.classList.add('hidden');
    frag.append(line);
  }
  box.append(frag);
  while (box.childElementCount > 5000) box.firstElementChild.remove();
  if ($('logFollow').checked) box.scrollTop = box.scrollHeight;
}
$('logProblems').addEventListener('change', () => {
  const only = $('logProblems').checked;
  for (const n of $('logBox').children) n.classList.toggle('hidden', only && n.dataset.level !== 'WARN' && n.dataset.level !== 'ERROR');
});

async function pollLive() {
  clearTimeout(liveTimer);
  try {
    const data = await api(`/jobs/current?after=${state.logSeq}${currentJobId ? `&job=${currentJobId}` : ''}`);
    renderLive(data);
  } catch { /* shown on next poll */ }
  liveTimer = setTimeout(pollLive, state.running ? 2000 : 6000);
}

function setIdle() {
  state.running = null;
  const pill = $('jobPill');
  pill.textContent = 'Boşta';
  pill.className = 'pill pill-idle';
  $('runBusy').classList.add('hidden');
  $('startBtn').disabled = false;
}

function renderLive(data) {
  const pill = $('jobPill');
  if (!data.job) {
    // Nothing running and no just-finished job to show.
    if (!currentJobId && !finalShownId) {
      $('liveEmpty').classList.remove('hidden');
      $('liveJob').classList.add('hidden');
    }
    setIdle();
    return;
  }

  const job = data.job;
  const finished = !data.running;
  if (currentJobId !== job.id) {
    currentJobId = job.id;
    finalShownId = null;
    state.logSeq = 0;
    $('logBox').replaceChildren();
    $('liveDone').classList.add('hidden');
  }
  if (finished) {
    setIdle();
  } else {
    state.running = job;
    pill.textContent = data.stopping ? 'Durduruluyor…' : `İş çalışıyor · ${job.startedBy}`;
    pill.className = 'pill pill-run';
    $('runBusy').textContent = `${job.startedBy} kullanıcısının başlattığı iş çalışıyor. Yeni iş, bu iş bitince başlatılabilir.`;
    $('runBusy').classList.remove('hidden');
    $('startBtn').disabled = true;
  }

  $('liveEmpty').classList.add('hidden');
  $('liveJob').classList.remove('hidden');
  $('liveMode').replaceWith(Object.assign(modeBadge(job.dryRun), { id: 'liveMode' }));
  $('liveTitle').textContent = job.folderNames.join(', ');
  $('liveMeta').textContent = `Ortam: ${job.environment || '—'} · Başlatan: ${job.startedBy} · ${fmtDate(job.startedAt)} · Süre: ${fmtDuration(job.startedAt, job.finishedAt)} · Eşleme: ${job.mappingName}` +
    (job.verifyAfterSave ? ' · Doğrulama açık' : '');
  $('stopBtn').classList.toggle('hidden', finished);
  $('stopBtn').disabled = data.stopping;
  $('stopBtn').textContent = data.stopping ? 'Durduruluyor…' : 'Durdur';

  const p = data.progress;
  const pct = p.total ? Math.round((p.finished / p.total) * 100) : 0;
  $('liveBar').style.width = pct + '%';
  $('livePhase').textContent = finished ? `Bitti: ${(JOB_STATUS[job.status] || { tr: job.status }).tr}` : translatePhase(p.phase);
  $('liveCount').textContent = p.total ? `${p.finished} / ${p.total} rapor (%${pct})` : '';
  tiles($('liveTiles'), p.counts, null, problemTiles(p.customSql, p.customSqlUnknown, p.logErrors, p.logWarnings));

  if (data.log.length) {
    appendLog(data.log);
    state.logSeq = data.log[data.log.length - 1].seq;
  }
  if (data.log.length >= 1000) { setTimeout(pollLive, 50); return; } // catch up quickly

  if (finished) {
    $('liveDone').replaceChildren('İş bitti. ', el('a', { href: '#', onclick: (e) => { e.preventDefault(); showTab('history'); openJob(job.id); } }, 'Sonuçları görüntüle'));
    $('liveDone').classList.remove('hidden');
    $('liveEmpty').classList.add('hidden');
    finalShownId = job.id;
    currentJobId = null; // shown in full; stop asking for it
  }
}

/** Tiles for custom SQL and log problems; clicking the log tiles shows only warnings and errors. */
function problemTiles(customSql, customSqlUnknown, logErrors, logWarnings) {
  const onlyProblems = () => { $('logProblems').checked = true; $('logProblems').dispatchEvent(new Event('change')); $('logBox').scrollIntoView({ behavior: 'smooth' }); };
  return [
    { n: customSql, label: 'Custom SQL olan rapor', cls: 'warn' },
    { n: customSqlUnknown, label: 'Custom SQL belirlenemeyen rapor', cls: 'warn', title: 'Sorgu planı okunamadı (ör. servis hesabının yetkisi yok, context prompt)' },
    { n: logErrors, label: "Log'da hata", cls: 'err', onclick: onlyProblems, title: 'Tıklayınca yalnızca uyarı ve hatalar gösterilir' },
    { n: logWarnings, label: "Log'da uyarı", cls: 'warn', onclick: onlyProblems, title: 'Tıklayınca yalnızca uyarı ve hatalar gösterilir' },
  ];
}

function translatePhase(p) {
  if (!p) return '';
  return p.replace('Starting', 'Başlıyor').replace('Listing documents', 'Raporlar listeleniyor')
    .replace('Verifying batch', 'Doğrulanıyor: grup').replace('Batch', 'Grup')
    .replace('Describing sources', 'Kaynaklar adlandırılıyor').replace('Writing report', 'Rapor yazılıyor');
}

$('stopBtn').addEventListener('click', async () => {
  if (!state.running) return;
  const ok = await confirmDialog({
    title: 'İşi durdur',
    body: el('p', {}, 'Yeni rapor açılmaz; o anda işlenen raporlar bitirilip rapor dosyası yazılır. Yarım kalan rapor olmaz.'),
    okText: 'Durdur', danger: true,
  });
  if (!ok) return;
  try { await api(`/jobs/${state.running.id}/stop`, { method: 'POST' }); pollLive(); } catch (e) { alert(e.message); }
});
$('jobPill').addEventListener('click', () => { if (state.running) showTab('live'); });

// ---------------------------------------------------------------------------
// History tab
// ---------------------------------------------------------------------------
async function loadHistory() {
  const tbody = document.querySelector('#historyTable tbody');
  try {
    const jobs = await api('/jobs');
    tbody.replaceChildren();
    if (jobs.length === 0) tbody.append(el('tr', {}, el('td', { colspan: 8, class: 'muted' }, 'Henüz çalıştırma yok.')));
    for (const j of jobs) {
      const summary = Object.entries(j.counts || {}).filter(([k]) => k !== 'NoMatch')
        .map(([k, v]) => `${statusInfo(k).tr}: ${v}`).join(' · ');
      tbody.append(el('tr', { 'data-id': j.id, onclick: () => openJob(j.id) },
        el('td', {}, fmtDate(j.startedAt)), el('td', {}, j.startedBy), el('td', {}, j.environment || '—'), el('td', {}, modeBadge(j.dryRun)),
        el('td', {}, j.folderNames.join(', ')), el('td', {}, jobBadge(j.status)),
        el('td', { class: 'small' }, j.status === 'Running' || j.status === 'Interrupted' || j.status === 'Failed' && !j.total ? '' : `${j.total} rapor${summary ? ' · ' + summary : ''}`),
        el('td', {}, j.finishedAt || j.status === 'Running' ? fmtDuration(j.startedAt, j.finishedAt) : '—')));
    }
  } catch (e) {
    tbody.replaceChildren(el('tr', {}, el('td', { colspan: 8 }, e.message)));
  }
  loadAudit();
}
$('historyRefresh').addEventListener('click', loadHistory);

const detail = { job: null, results: [], statuses: new Set(), shown: 300 };

async function openJob(id) {
  for (const tr of document.querySelectorAll('#historyTable tbody tr')) tr.classList.toggle('sel', tr.dataset.id === id);
  const data = await api(`/jobs/${id}`);
  const j = data.job;
  detail.job = j;
  detail.results = data.results;
  detail.statuses = new Set();
  detail.shown = 300;
  $('jobDetail').classList.remove('hidden');
  $('detailTitle').replaceChildren(modeBadge(j.dryRun), ' ', j.folderNames.join(', '), ' ', jobBadge(j.status));
  $('detailMeta').textContent = `Ortam: ${j.environment || '—'}${j.environmentHost ? ` (${j.environmentHost})` : ''} · Başlatan: ${j.startedBy} · ${fmtDate(j.startedAt)} → ${j.finishedAt ? `${fmtDate(j.finishedAt)} (${fmtDuration(j.startedAt, j.finishedAt)})` : '—'} · Klasör ID: ${j.folderIds.join(', ')} · Eşleme: ${j.mappingName} (${j.mappingVersion})` +
    (j.stoppedBy ? ` · Durduran: ${j.stoppedBy}` : '');
  const err = $('detailError');
  err.classList.toggle('hidden', !j.error);
  err.textContent = j.error || '';
  $('dlReport').href = `api/jobs/${id}/report`;
  $('dlReport').classList.toggle('hidden', !j.reportFile);
  $('dlLog').href = `api/jobs/${id}/log`;
  $('dlMapping').href = `api/jobs/${id}/mapping`;

  const counts = {};
  for (const r of detail.results) counts[r.status] = (counts[r.status] || 0) + 1;
  const customSql = detail.results.filter((r) => (r.customSql || '').includes('YES:')).length;
  const customSqlUnknown = detail.results.filter((r) => (r.customSql || '').includes('UNKNOWN:')).length;
  tiles($('detailTiles'), counts, j.total, problemTiles(customSql, customSqlUnknown, 0, 0).slice(0, 2).concat([
    { n: j.logErrors || 0, label: "Log'da hata", cls: 'err', onclick: () => window.open(`api/jobs/${id}/log`), title: 'Logu açar' },
    { n: j.logWarnings || 0, label: "Log'da uyarı", cls: 'warn', onclick: () => window.open(`api/jobs/${id}/log`), title: 'Logu açar' },
  ]));

  const chips = $('statusChips');
  chips.replaceChildren();
  for (const k of STATUS_ORDER.filter((s) => counts[s])) {
    const chip = el('button', { class: 'chip chip-filter' }, `${statusInfo(k).tr} (${counts[k]})`);
    chip.addEventListener('click', () => {
      if (detail.statuses.has(k)) detail.statuses.delete(k); else detail.statuses.add(k);
      chip.classList.toggle('on', detail.statuses.has(k));
      detail.shown = 300;
      renderResults();
    });
    chips.append(chip);
  }
  renderResults();
  $('jobDetail').scrollIntoView({ behavior: 'smooth', block: 'start' });
}

function renderResults() {
  const q = $('resultSearch').value.trim().toLocaleLowerCase('tr-TR');
  const customOnly = $('resultCustom').checked;
  const rows = detail.results.filter((r) =>
    (detail.statuses.size === 0 || detail.statuses.has(r.status)) &&
    (!customOnly || (r.customSql || '').startsWith('YES')) &&
    (!q || `${r.documentId} ${r.documentCuid} ${r.documentName} ${r.details}`.toLocaleLowerCase('tr-TR').includes(q)));
  rows.sort((a, b) => STATUS_ORDER.indexOf(a.status) - STATUS_ORDER.indexOf(b.status) || a.documentName.localeCompare(b.documentName, 'tr'));
  const tbody = document.querySelector('#resultTable tbody');
  tbody.replaceChildren();
  for (const r of rows.slice(0, detail.shown)) {
    tbody.append(el('tr', {},
      el('td', {}, r.documentId),
      el('td', {}, r.documentName, el('span', { class: 'cuid' }, r.documentCuid)),
      el('td', {}, statusBadge(r.status)),
      el('td', { class: 'small' }, (r.customSql || '').replace('YES:', 'Var:').replace('UNKNOWN:', 'Bilinmiyor:')),
      el('td', { class: 'small' }, r.details)));
  }
  const more = $('resultMore');
  more.replaceChildren(`${rows.length} rapor gösteriliyor${rows.length > detail.shown ? ` (ilk ${detail.shown})` : ''}. `);
  if (rows.length > detail.shown) {
    more.append(el('a', { href: '#', onclick: (e) => { e.preventDefault(); detail.shown += 500; renderResults(); } }, 'Daha fazla göster'));
  }
}
$('resultSearch').addEventListener('input', () => { detail.shown = 300; renderResults(); });
$('resultCustom').addEventListener('change', () => { detail.shown = 300; renderResults(); });

const AUDIT_ACTIONS = { 'job.start': 'İş başlattı', 'job.stop': 'İşi durdurdu', 'job.end': 'İş bitti', 'mapping.activate': 'Eşleme dosyası etkinleştirdi' };
async function loadAudit() {
  const tbody = document.querySelector('#auditTable tbody');
  try {
    const items = await api('/audit');
    tbody.replaceChildren(...items.map((a) => el('tr', {},
      el('td', {}, fmtDate(a.time)), el('td', {}, a.user), el('td', {}, AUDIT_ACTIONS[a.action] || a.action),
      el('td', { class: 'small muted' }, a.details ? JSON.stringify(a.details) : ''))));
  } catch (e) {
    tbody.replaceChildren(el('tr', {}, el('td', { colspan: 4 }, e.message)));
  }
}

// ---------------------------------------------------------------------------
// Mapping tab
// ---------------------------------------------------------------------------
const mapState = { rows: [], shown: 300, file: null };

async function loadMapping() {
  try {
    const m = await api('/mapping');
    state.mapping = m.current;
    mapState.rows = m.rows;
    const cur = $('mapCurrent');
    if (!m.current) {
      cur.replaceChildren(el('span', { class: 'field-msg err' }, 'Henüz eşleme dosyası yüklenmedi.'));
    } else {
      cur.replaceChildren(el('dl', { class: 'kv' },
        el('dt', {}, 'Dosya'), el('dd', {}, m.current.originalName),
        el('dt', {}, 'Satır'), el('dd', {}, m.current.rows),
        el('dt', {}, 'Yükleyen'), el('dd', {}, m.current.uploadedBy),
        el('dt', {}, 'Yüklenme'), el('dd', {}, fmtDate(m.current.uploadedAt)),
        el('dt', {}, 'Sürüm'), el('dd', {}, m.current.version),
        el('dt', {}, ''), el('dd', {}, el('a', { class: 'btn', href: 'api/mapping/current/file' }, 'İndir'))));
    }
    const hist = document.querySelector('#mapHistory tbody');
    hist.replaceChildren();
    if (m.history.length === 0) hist.append(el('tr', {}, el('td', { colspan: 5, class: 'muted' }, 'Kayıt yok.')));
    for (const h of m.history) {
      hist.append(el('tr', {}, el('td', {}, fmtDate(h.uploadedAt)), el('td', {}, h.uploadedBy), el('td', {}, h.originalName, m.current && h.version === m.current.version ? el('span', { class: 'st st-ok', style: 'margin-left:8px' }, 'etkin') : null),
        el('td', {}, h.rows), el('td', {}, el('a', { href: `api/mapping/${h.version}/file` }, 'İndir'))));
    }
    renderMapRows();
  } catch (e) {
    $('mapCurrent').textContent = e.message;
  }
}

function renderMapRows() {
  const q = $('mapSearch').value.trim().toLowerCase();
  const rows = mapState.rows.map((r, i) => ({ ...r, n: i + 1 }))
    .filter((r) => !q || `${r.source} ${r.target}`.toLowerCase().includes(q));
  const tbody = document.querySelector('#mapTable tbody');
  tbody.replaceChildren(...rows.slice(0, mapState.shown).map((r) => el('tr', {}, el('td', { class: 'muted' }, r.n), el('td', {}, r.source), el('td', {}, r.target))));
  const more = $('mapMore');
  more.replaceChildren(`${rows.length} eşleme${rows.length > mapState.shown ? ` (ilk ${mapState.shown} gösteriliyor) ` : ''}`);
  if (rows.length > mapState.shown) more.append(el('a', { href: '#', onclick: (e) => { e.preventDefault(); mapState.shown += 1000; renderMapRows(); } }, 'Daha fazla göster'));
}
$('mapSearch').addEventListener('input', () => { mapState.shown = 300; renderMapRows(); });

async function sendMapping(activate) {
  const form = new FormData();
  form.append('file', mapState.file);
  return api(`/mapping?activate=${activate}`, { method: 'POST', body: form });
}

function renderValidation(v, activatedInfo) {
  const box = $('mapValidation');
  box.replaceChildren();
  if (activatedInfo) {
    box.append(el('div', { class: 'notice notice-ok' }, `Etkinleştirildi: ${activatedInfo.originalName} (${activatedInfo.rows} satır). Sonraki işler bu dosyayı kullanacak.`));
    return;
  }
  box.append(el('div', { class: 'notice ' + (v.ok ? 'notice-ok' : 'notice-err') },
    v.ok ? `Dosya geçerli: ${v.rows} satır, ${v.usableMappings} kullanılabilir eşleme.` : 'Dosyada hata var, etkinleştirilemez.',
    v.errors.length ? el('ul', {}, v.errors.map((e) => el('li', {}, e))) : null));
  if (v.warnings.length) box.append(el('div', { class: 'notice notice-warn' }, 'Uyarılar:', el('ul', {}, v.warnings.map((w) => el('li', {}, w)))));
}

$('mapFile').addEventListener('change', async () => {
  mapState.file = $('mapFile').files[0] || null;
  $('mapActivate').disabled = true;
  $('mapValidation').replaceChildren();
  if (!mapState.file) return;
  $('mapValidation').append(el('div', { class: 'muted' }, 'Dosya kontrol ediliyor…'));
  try {
    const r = await sendMapping(false);
    renderValidation(r.validation);
    $('mapActivate').disabled = !r.validation.ok;
  } catch (e) {
    $('mapValidation').replaceChildren(el('div', { class: 'notice notice-err' }, e.message));
  }
});

$('mapActivate').addEventListener('click', async () => {
  if (!mapState.file) return;
  const ok = await confirmDialog({
    title: 'Eşleme dosyasını etkinleştir',
    body: el('p', {}, `"${mapState.file.name}" etkin dosya olacak. Mevcut dosya geçmişte saklanır.`),
    okText: 'Etkinleştir',
  });
  if (!ok) return;
  try {
    const r = await sendMapping(true);
    renderValidation(r.validation, r.activated);
    $('mapActivate').disabled = true;
    $('mapFile').value = '';
    mapState.file = null;
    loadMapping();
  } catch (e) {
    $('mapValidation').replaceChildren(el('div', { class: 'notice notice-err' }, e.message));
  }
});

// ---------------------------------------------------------------------------
// Start
// ---------------------------------------------------------------------------
(async function init() {
  try {
    state.me = await api('/me');
  } catch (e) {
    showDenied(`Oturum bilgisi alınamadı: ${e.message}`);
    return;
  }
  $('userName').textContent = state.me.user;
  if (!state.me.allowed) {
    showDenied(`${state.me.user} hesabı yetkili AD grubunda değil. Erişim için sistem yöneticinizle görüşün.`);
    return;
  }
  renderEnvironments();
  renderFolderChips();
  loadRunMapping();
  pollLive();
})();
