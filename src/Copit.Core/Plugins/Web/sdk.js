// Copit-Plugin-SDK für die Oberfläche. Einbinden: <script src="/copit/sdk.js"></script>
// window.copit.invoke(method, args)      → Methode der Plugin-DLL
// window.copit.host.service(serverId, method, path, body) → Anfrage an den Plugin-Dienst (Token/Zertifikat macht Copit)
// window.copit.ui.*                       → Bausteine: Server-Leiste, JSON-Editor, Code-Editor, Dialoge, Toasts
(function () {
  const cfg = window.__copit || {};
  async function post(path, body) {
    const r = await fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Copit-Session': cfg.token || '' }, body: JSON.stringify(body ?? {}) });
    let j; try { j = await r.json(); } catch { throw new Error('Ungültige Antwort von Copit (' + r.status + ')'); }
    if (!j.ok) throw new Error(j.error || ('Fehler ' + r.status));
    return j.result;
  }
  const api = (op, body) => post(`/api/${cfg.plugin}/host/${op}`, body);

  const copit = {
    plugin: cfg.plugin,
    invoke: (method, args) => post(`/api/${cfg.plugin}/invoke`, { method, args }),
    host: {
      info: () => api('info'),
      servers: () => api('servers'),
      saveServer: (server, token) => api('saveServer', { server, token }),
      removeServer: id => api('removeServer', { id }),
      testServer: id => api('testServer', { id }),
      resetCert: id => api('resetCert', { id }),
      /** Anfrage an den Dienst. Liefert { status, ok, json, text }. */
      service: (serverId, method, path, body) => api('service', { serverId, method, path, body }),
      /** Wie service(), wirft aber bei Fehlern und liefert direkt das JSON. */
      async call(serverId, method, path, body) {
        const r = await api('service', { serverId, method, path, body });
        if (!r.ok) throw new Error((r.json && r.json.error) || r.text || ('Dienst-Fehler ' + r.status));
        return r.json ?? r.text;
      },
      get: key => api('getSetting', { key }),
      set: (key, value) => api('setSetting', { key, value }),
      notify: (title, message, level) => api('notify', { title, message, level }),
    },
    ui: {},
  };

  // ------------------------------------------------------------------ DOM-Helfer
  function el(tag, attrs, ...kids) {
    const e = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v == null || v === false) continue;
      if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
      else if (k === 'class') e.className = v;
      else if (k === 'html') e.innerHTML = v;
      else if (k === 'style' && typeof v === 'object') Object.assign(e.style, v);
      else e.setAttribute(k, v === true ? '' : v);
    }
    for (const k of kids.flat()) if (k != null && k !== false) e.append(k.nodeType ? k : document.createTextNode(String(k)));
    return e;
  }
  copit.ui.el = el;

  copit.ui.toast = function (msg, level) {
    const t = el('div', { class: 'toast ' + (level || '') }, msg);
    document.body.append(t);
    setTimeout(() => t.remove(), level === 'err' ? 7000 : 3500);
  };
  copit.ui.error = e => copit.ui.toast((e && e.message) || String(e), 'err');

  copit.ui.modal = function (title, body, buttons) {
    return new Promise(resolve => {
      const back = el('div', { class: 'modal-back' });
      const close = v => { back.remove(); resolve(v); };
      const box = el('div', { class: 'modal stack' }, el('h2', {}, title), body,
        el('div', { class: 'row', style: { justifyContent: 'flex-end' } },
          ...(buttons || [['Abbrechen', null], ['OK', true, 'primary']]).map(([label, val, cls]) => el('button', { class: cls || '', onclick: () => close(typeof val === 'function' ? val() : val) }, label))));
      back.append(box);
      back.addEventListener('mousedown', e => { if (e.target === back) close(null); });
      document.body.append(back);
      const first = box.querySelector('input,textarea,select'); if (first) first.focus();
    });
  };
  copit.ui.confirm = (title, text, ok) => copit.ui.modal(title, el('div', { class: 'text2' }, text), [['Abbrechen', false], [ok || 'OK', true, 'primary']]);
  copit.ui.prompt = async (title, label, value) => {
    const inp = el('input', { value: value || '' });
    inp.addEventListener('keydown', e => { if (e.key === 'Enter') inp.closest('.modal').querySelector('button.primary').click(); });
    return copit.ui.modal(title, el('label', {}, label, inp), [['Abbrechen', null], ['OK', () => inp.value, 'primary']]);
  };

  // ------------------------------------------------------------------ Server-Leiste
  // Zeigt die Server dieses Plugins als Auswahl + Verwaltung (hinzufügen, testen, bearbeiten, entfernen).
  copit.ui.serverBar = function (container, onChange, opts) {
    opts = opts || {};
    let servers = [], current = null;
    const select = el('select', { onchange: () => { current = select.value; save(); onChange(current, servers.find(s => s.id === current)); } });
    const status = el('span', { class: 'muted' });
    const bar = el('div', { class: 'row' }, el('span', { class: 'caption' }, 'Server'), select,
      el('button', { class: 'chip', onclick: () => edit(null) }, '+ Server'),
      el('button', { class: 'chip', onclick: () => current && edit(servers.find(s => s.id === current)) }, 'Bearbeiten'),
      el('button', { class: 'chip', onclick: test }, 'Testen'), status);
    container.append(bar);
    async function save() { try { await copit.host.set('lastServer', current); } catch { } }
    async function load(select_) {
      servers = await copit.host.servers();
      select.innerHTML = '';
      if (!servers.length) select.append(el('option', { value: '' }, '– kein Server –'));
      for (const s of servers) select.append(el('option', { value: s.id }, `${s.name} (${s.url})`));
      const last = select_ || (await copit.host.get('lastServer'));
      current = servers.find(s => s.id === last) ? last : servers[0]?.id || null;
      if (current) select.value = current;
      onChange(current, servers.find(s => s.id === current));
      if (!servers.length) status.textContent = opts.empty || 'Noch kein Server – „+ Server“ und Adresse/Token des Dienstes eintragen.';
      else status.textContent = '';
    }
    async function test() {
      if (!current) return;
      status.innerHTML = '<span class="spin"></span> prüfe…';
      try {
        const h = await copit.host.testServer(current);
        status.innerHTML = '';
        status.append(el('span', { class: h.tokenOk ? 'ok' : 'err' }, h.tokenOk ? `✓ ${h.name || h.id} ${h.version || ''} · ${h.machine || ''}` : '✗ Token falsch'));
      } catch (e) { status.innerHTML = ''; status.append(el('span', { class: 'err' }, '✗ ' + e.message)); }
    }
    async function edit(s) {
      const name = el('input', { value: s?.name || '', placeholder: 'z. B. Web-Server Produktion' });
      const url = el('input', { value: s?.url || '', placeholder: 'https://server01:' + (opts.port || 7480) });
      const token = el('input', { type: 'password', placeholder: s?.hasToken ? 'unverändert lassen' : 'Token des Dienstes (Ausgabe von „… token“)' });
      const notes = el('input', { value: s?.notes || '' });
      const body = el('div', { class: 'stack' },
        el('label', {}, 'Name', name), el('label', {}, 'Adresse des Dienstes', url), el('label', {}, 'Token', token), el('label', {}, 'Notiz', notes),
        el('div', { class: 'muted' }, 'Das Zertifikat des Dienstes wird beim ersten Verbinden gemerkt. Ändert es sich, verweigert Copit die Verbindung.'));
      const buttons = [['Abbrechen', null]];
      if (s) buttons.unshift(['Entfernen', 'remove', 'danger']);
      buttons.push(['Speichern & testen', true, 'primary']);
      const r = await copit.ui.modal(s ? 'Server bearbeiten' : 'Server hinzufügen', body, buttons);
      try {
        if (r === 'remove') { if (await copit.ui.confirm('Server entfernen?', s.name, 'Entfernen')) { await copit.host.removeServer(s.id); await load(); } return; }
        if (!r) return;
        const res = await copit.host.saveServer({ id: s?.id, name: name.value, url: url.value, notes: notes.value }, token.value || null);
        await load(res.id);
        if (res.error) copit.ui.toast('Gespeichert, aber nicht erreichbar: ' + res.error, 'err');
        else if (res.health && res.health.tokenOk === false) copit.ui.toast('Erreichbar, aber das Token ist falsch.', 'err');
        else copit.ui.toast('Verbunden mit ' + ((res.health && res.health.machine) || url.value), 'ok');
      } catch (e) { copit.ui.error(e); }
    }
    load().catch(copit.ui.error);
    return { reload: load, get current() { return current; }, get server() { return servers.find(s => s.id === current); } };
  };

  // ------------------------------------------------------------------ Code-Editor
  // Textarea mit Zeilennummern, Tab = Einrückung, Strg+S = onSave. validate(text) → Fehlertext oder null.
  copit.ui.codeEditor = function (container, text, opts) {
    opts = opts || {};
    const gutter = el('div', { class: 'gutter' });
    const ta = el('textarea', { spellcheck: 'false', wrap: 'off' });
    const err = el('div', { class: 'err', style: { minHeight: '18px', fontSize: '12px' } });
    const box = el('div', { class: 'code' }, gutter, ta);
    container.append(box, err);
    ta.value = text || '';
    const lines = () => { const n = ta.value.split('\n').length; gutter.textContent = Array.from({ length: n }, (_, i) => i + 1).join('\n'); };
    const check = () => { const m = opts.validate ? opts.validate(ta.value) : null; err.textContent = m || ''; box.classList.toggle('error', !!m); return !m; };
    ta.addEventListener('input', () => { lines(); check(); opts.onChange && opts.onChange(ta.value); });
    ta.addEventListener('scroll', () => { gutter.scrollTop = ta.scrollTop; });
    ta.addEventListener('keydown', e => {
      if (e.key === 'Tab') {
        e.preventDefault();
        const s = ta.selectionStart, en = ta.selectionEnd, ind = opts.indent || '  ';
        ta.setRangeText(ind, s, en, 'end'); ta.dispatchEvent(new Event('input'));
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') { e.preventDefault(); opts.onSave && opts.onSave(ta.value); }
    });
    lines(); check();
    return { get value() { return ta.value; }, set value(v) { ta.value = v; lines(); check(); }, valid: check, focus: () => ta.focus(), goto(line) { const p = ta.value.split('\n').slice(0, line - 1).join('\n').length + 1; ta.focus(); ta.setSelectionRange(p, p); } };
  };

  // ------------------------------------------------------------------ JSON-Editor (grafisch)
  // Baum mit editierbaren Werten, Typwahl, Schlüssel umbenennen, Einträge hinzufügen/entfernen.
  copit.ui.jsonEditor = function (container, value, onChange) {
    let root = value === undefined ? {} : JSON.parse(JSON.stringify(value));
    const collapsed = new Set();
    const wrap = el('div', { class: 'jt' });
    container.append(wrap);
    const changed = () => { render(); onChange && onChange(root); };
    const typeOf = v => v === null ? 'null' : Array.isArray(v) ? 'array' : typeof v;
    const blank = t => ({ string: '', number: 0, boolean: false, null: null, object: {}, array: [] })[t];

    function setAt(path, v) { if (!path.length) { root = v; return; } let o = root; for (const k of path.slice(0, -1)) o = o[k]; o[path[path.length - 1]] = v; }
    function del(path) { let o = root; for (const k of path.slice(0, -1)) o = o[k]; Array.isArray(o) ? o.splice(path[path.length - 1], 1) : delete o[path[path.length - 1]]; }
    function rename(path, nk) {
      let o = root; for (const k of path.slice(0, -1)) o = o[k];
      const old = path[path.length - 1]; if (nk === old || !nk) return;
      if (Object.prototype.hasOwnProperty.call(o, nk)) { copit.ui.toast(`„${nk}“ gibt es schon.`, 'err'); return; }
      const entries = Object.entries(o).map(([k, v]) => [k === old ? nk : k, v]);
      for (const k of Object.keys(o)) delete o[k];
      for (const [k, v] of entries) o[k] = v;
    }
    async function add(path, v) {
      const t = typeOf(v);
      if (t === 'array') { v.push(''); changed(); return; }
      const k = await copit.ui.prompt('Eintrag hinzufügen', 'Schlüssel', '');
      if (!k) return;
      if (Object.prototype.hasOwnProperty.call(v, k)) { copit.ui.toast(`„${k}“ gibt es schon.`, 'err'); return; }
      v[k] = ''; collapsed.delete(path.join('.')); changed();
    }

    function node(key, v, path, parentType) {
      const t = typeOf(v), id = path.join('.'), container_ = t === 'object' || t === 'array';
      const line = el('div', { class: 'line' });
      const tog = el('span', { class: 'tog', onclick: () => { collapsed.has(id) ? collapsed.delete(id) : collapsed.add(id); render(); } }, container_ ? (collapsed.has(id) ? '▸' : '▾') : '');
      line.append(tog);
      if (key !== null) {
        const k = el('span', { class: 'key', contenteditable: parentType === 'object' ? 'true' : null, title: parentType === 'object' ? 'Klicken zum Umbenennen' : null }, parentType === 'array' ? `[${key}]` : key);
        if (parentType === 'object') {
          k.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); k.blur(); } });
          k.addEventListener('blur', () => { const nk = k.textContent.trim(); if (nk !== key) { rename(path, nk); changed(); } });
        }
        line.append(k, el('span', { class: 'muted' }, ':'));
      }
      if (container_) {
        const n = t === 'array' ? v.length : Object.keys(v).length;
        line.append(el('span', { class: 'meta' }, t === 'array' ? `[ ${n} ]` : `{ ${n} }`));
      } else {
        const inp = el('input', { class: 'val ' + (t === 'number' ? 'num' : t === 'boolean' ? 'bool' : ''), value: t === 'null' ? 'null' : String(v) });
        if (t === 'null') inp.disabled = true;
        inp.addEventListener('change', () => {
          let nv = inp.value;
          if (t === 'number') { nv = Number(nv); if (Number.isNaN(nv)) { copit.ui.toast('Keine Zahl', 'err'); render(); return; } }
          if (t === 'boolean') nv = /^(true|1|ja|yes)$/i.test(inp.value.trim());
          setAt(path, nv); onChange && onChange(root);
        });
        line.append(inp);
      }
      const acts = el('span', { class: 'acts' });
      const type = el('select', { class: 'type', title: 'Typ ändern' }, ...['string', 'number', 'boolean', 'null', 'object', 'array'].map(x => el('option', { value: x, selected: x === t }, x)));
      type.addEventListener('change', () => {
        const nt = type.value; let nv = blank(nt);
        if (nt === 'string' && !container_ && t !== 'null') nv = String(v);
        if (nt === 'number' && !container_ && !Number.isNaN(Number(v))) nv = Number(v);
        setAt(path, nv); changed();
      });
      if (path.length) acts.append(type);
      if (container_) acts.append(el('button', { class: 'ghost', title: 'Eintrag hinzufügen', onclick: () => add(path, v) }, '+'));
      if (path.length) acts.append(el('button', { class: 'ghost danger', title: 'Entfernen', onclick: () => { del(path); changed(); } }, '✕'));
      line.append(acts);
      const frag = el('div', {}, line);
      if (container_ && !collapsed.has(id)) {
        const kids = el('div', { class: 'node' });
        const entries = t === 'array' ? v.map((x, i) => [i, x]) : Object.entries(v);
        for (const [k2, v2] of entries) kids.append(node(k2, v2, [...path, k2], t));
        frag.append(kids);
      }
      return frag;
    }
    function render() { wrap.innerHTML = ''; wrap.append(node(null, root, [], null)); }
    render();
    return {
      get value() { return root; }, set value(v) { root = JSON.parse(JSON.stringify(v)); render(); },
      expandAll() { collapsed.clear(); render(); },
      collapseAll() { const walk = (v, p) => { if (v && typeof v === 'object') { if (p.length) collapsed.add(p.join('.')); for (const [k, x] of Object.entries(v)) walk(x, [...p, k]); } }; walk(root, []); render(); },
    };
  };

  // JSON mit Kommentaren (appsettings erlaubt // und /* */) und Trailing Commas lesen
  copit.ui.parseJsonc = function (text) {
    let out = '', i = 0, inStr = false;
    while (i < text.length) {
      const c = text[i], n = text[i + 1];
      if (inStr) { out += c; if (c === '\\') { out += n; i += 2; continue; } if (c === '"') inStr = false; i++; continue; }
      if (c === '"') { inStr = true; out += c; i++; continue; }
      if (c === '/' && n === '/') { while (i < text.length && text[i] !== '\n') i++; continue; }
      if (c === '/' && n === '*') { i += 2; while (i < text.length && !(text[i] === '*' && text[i + 1] === '/')) i++; i += 2; continue; }
      out += c; i++;
    }
    return JSON.parse(out.replace(/,(\s*[}\]])/g, '$1'));
  };

  copit.ui.tabs = function (container, items, onSelect) {
    const bar = el('div', { class: 'tabs' });
    let cur = items[0][0];
    const draw = () => { bar.innerHTML = ''; for (const [k, label] of items) bar.append(el('button', { class: k === cur ? 'on' : '', onclick: () => { cur = k; draw(); onSelect(k); } }, label)); };
    draw(); container.append(bar);
    return { get current() { return cur; }, select(k) { cur = k; draw(); onSelect(k); } };
  };

  copit.ui.fmtDate = s => { try { return new Date(s).toLocaleString('de-DE'); } catch { return s; } };
  window.copit = copit;
})();
