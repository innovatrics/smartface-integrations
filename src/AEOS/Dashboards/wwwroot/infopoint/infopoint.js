/* Infopoint kiosk client. Renders the server's screen state; never decides who is logged in.
   Screen types register a renderer: Infopoint.register(type, { idle(view, state), session(view, state), help(state) }).
   All text goes through textContent (names come from AEOS). */
(function () {
  'use strict';

  var renderers = {};
  var ICONS = (window.__INFOPOINT_ICONS__ || '/tricsy/icons/tricsy-icons.svg') + '#';

  /* Languages (i18n.js): every text that reaches the screen goes through tr(). Keys are the English texts; {x}
     placeholders match locker names, numbers and people, which are put back into the translation. English and any
     text without a translation stay as they are. The choice lasts until the session ends, then back to the default. */
  var I18N = window.__INFOPOINT_I18N__ || { languages: [{ code: 'en', label: 'EN' }], texts: {}, months: {} };
  var DEFAULT_LANG = I18N.languages[0].code;
  var lang = DEFAULT_LANG;
  var templates = {};
  var MONTHS_EN = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

  function compile(code) {
    var dict = I18N.texts[code] || {};
    return Object.keys(dict).filter(function (k) { return k.indexOf('{') >= 0; }).map(function (k) {
      var names = [];
      var src = k.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{(\w+)\}/g, function (m, n) { names.push(n); return '(.+?)'; });
      return { key: k, names: names, re: new RegExp('^' + src + '$'), literal: k.replace(/\{\w+\}/g, '').length };
    }).sort(function (a, b) { return b.literal - a.literal; }); // the most specific template wins
  }
  function translateDate(d) {
    var m = (I18N.months || {})[lang];
    return m ? String(d).replace(/\b(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\b/g, function (x) { return m[MONTHS_EN.indexOf(x)]; }) : d;
  }
  function fill(text, vars) {
    return String(text).replace(/\{(\w+)\}/g, function (m, n) {
      if (!(n in vars)) return m; // e.g. {s} of a live countdown template
      return n === 'date' ? translateDate(vars[n]) : tr(vars[n], true);
    });
  }
  function tr(text, inner) {
    if (lang === DEFAULT_LANG || text === null || text === undefined || text === '') return text;
    var s = String(text);
    var dict = I18N.texts[lang] || {};
    var key = s.trim();
    if (Object.prototype.hasOwnProperty.call(dict, key)) {
      var v = dict[key];
      return typeof v === 'function' ? v({}) : v;
    }
    if (inner) return s; // a captured value (locker, name, place): only exact texts are translated
    var list = templates[lang] || (templates[lang] = compile(lang));
    for (var i = 0; i < list.length; i++) {
      var m = list[i].re.exec(key);
      if (!m) continue;
      var vars = {};
      list[i].names.forEach(function (n, j) { vars[n] = m[j + 1]; });
      var val = dict[list[i].key];
      return fill(typeof val === 'function' ? val(vars) : val, vars);
    }
    return s;
  }

  function h(tag, attrs) {
    var el = document.createElement(tag);
    if (attrs) {
      Object.keys(attrs).forEach(function (k) {
        var v = attrs[k];
        if (v === null || v === undefined || v === false) return;
        if (k === 'class') el.className = v;
        else if (k === 'text') el.textContent = tr(v);
        else if (k === 'aria-label' || k === 'data-template') el.setAttribute(k, tr(v));
        else el.setAttribute(k, v === true ? '' : v);
      });
    }
    for (var i = 2; i < arguments.length; i++) append(el, arguments[i]);
    return el;
  }

  function append(el, child) {
    if (child === null || child === undefined || child === false) return;
    if (Array.isArray(child)) { child.forEach(function (c) { append(el, c); }); return; }
    el.appendChild(typeof child === 'string' ? document.createTextNode(tr(child)) : child);
  }

  function icon(name, cls) {
    var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'icon' + (cls ? ' ' + cls : ''));
    svg.setAttribute('aria-hidden', 'true');
    var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', ICONS + name);
    svg.appendChild(use);
    return svg;
  }

  /* Shared building blocks for the screen types. */
  var ui = {
    hero: function (text) { return h('h2', { class: 'kiosk__hero', text: text }); },
    lede: function (text) { return h('p', { class: 'kiosk__lede', text: text }); },
    eyebrow: function (text) { return h('span', { class: 'label-mono', text: text }); },
    glyph: function (name) { return h('div', { class: 'kiosk__glyph' }, icon(name)); },
    metric: function (label, value, delta) {
      return h('div', { class: 'metric' },
        h('span', { class: 'metric__label', text: label }),
        h('span', { class: 'metric__value', text: String(value) }),
        delta ? h('span', { class: 'metric__delta', text: delta }) : null);
    },
    alert: function (kind, iconName, text) {
      return h('div', { class: 'alert alert--' + kind, role: 'status' },
        h('span', { class: 'alert__icon' }, icon(iconName, 'icon--lg')),
        h('div', null, h('span', { class: 'kiosk__lede', text: text })));
    },
    /* Actions are not active yet (read-only phase): shown disabled so the layout can be reviewed. */
    actions: function (labels) {
      return h('div', { class: 'stack stack--tight' },
        h('div', { class: 'kiosk__actions' }, labels.map(function (l) {
          return h('button', { class: 'btn btn--lg', type: 'button', disabled: true, text: l });
        })),
        h('span', { class: 'label-spec', text: 'Actions are not active yet. Use the locker panel as before.' }));
    },
    /* A live action button: the server re-checks everything. */
    actionButton: function (label, action, locker, variant, iconName) {
      var b = h('button', { class: 'btn btn--lg' + (variant ? ' btn--' + variant : ''), type: 'button' },
        iconName ? icon(iconName, 'icon--lg') : null, label);
      b.addEventListener('click', function () { act(action, locker); });
      if (state.session && state.session.busy) b.disabled = true;
      return b;
    },
    /* Outcome of an action, shown for the countdown before the automatic log out. */
    result: function (se, texts) {
      var r = se.result;
      var ok = r.success;
      var title = ok ? (texts[r.kind] || 'Done') : 'Something went wrong';
      return h('div', { class: 'kiosk__main kiosk__result' },
        h('span', { class: ok ? 'badge' : 'badge badge--negative', text: ok ? (r.dryRun ? 'Done · dry run' : 'Done') : 'Error' }),
        h('p', { class: 'kiosk__result-status', text: fill(tr(title), { locker: r.locker }) }),
        ok ? null : ui.lede(r.message || ''),
        ui.lede('You will be logged out automatically.'));
    },
    lockerLine: function (l) {
      var meta = [];
      if (l.since) meta.push('since ' + l.since);
      if (l.duration) meta.push(l.duration);
      return h('div', { class: 'kiosk__locker' },
        h('span', { class: 'kiosk__number', text: l.name }),
        h('span', { class: 'label-spec', text: meta.join(' · ') }));
    },
    welcome: function (session) {
      return ui.hero(session.firstName ? 'Hi ' + session.firstName : 'Hello');
    },
    lastAction: function (session) {
      var a = session && session.lastAction;
      if (!a) return null;
      if (a.kind === 'opened') return ui.alert('positive', 'door-open', 'Locker ' + a.locker + ' opened. Please close the door when done.');
      if (a.kind === 'assigned') return ui.alert('positive', 'circle-check', 'Locker ' + a.locker + ' is now yours.');
      if (a.kind === 'freed') return ui.alert('positive', 'circle-check', 'Locker ' + a.locker + ' is released.');
      return null;
    }
  };

  var state = window.__INFOPOINT__ || {};
  var root = document.getElementById('kiosk-content');
  var timerEl = document.getElementById('kiosk-timer');
  var timerFill = document.getElementById('kiosk-timer-fill');
  var doneBtn = document.getElementById('kiosk-done');
  var statusEl = document.getElementById('kiosk-status');
  var methodEl = document.getElementById('kiosk-method');
  var helpState = document.getElementById('kiosk-help-state');
  var secondsEl = document.getElementById('kiosk-seconds');
  var confirmDlg = document.getElementById('kiosk-confirm');
  var confirmText = document.getElementById('kiosk-confirm-text');
  var confirmTitle = document.getElementById('kiosk-confirm-title');
  var confirmYes = document.getElementById('kiosk-confirm-yes');
  var sessionDeadline = 0;
  var sessionTotal = 1;

  function render(s) {
    var wasSession = state && state.mode === 'session';
    state = s || {};
    // The next person starts in the default language.
    if (wasSession && state.mode !== 'session' && lang !== DEFAULT_LANG && !state.preview) setLang(DEFAULT_LANG, true);
    var r = renderers[state.screenType];
    // A push redraws the screen: keep where each list was scrolled to (paged with ▼ or swiped).
    var scrolled = {};
    root.querySelectorAll(SCROLLERS).forEach(function (el, i) { scrolled[el.className + '#' + i] = el.scrollTop; });
    root.replaceChildren();
    root.className = 'kiosk__content';

    if (state.mode === 'unavailable' || !r) {
      root.className = 'kiosk__content kiosk__content--single';
      append(root, h('div', { class: 'kiosk__main' },
        ui.glyph('circle-alert'),
        ui.hero(state.message || 'This infopoint is not available.'),
        ui.lede('Please contact the reception.')));
    } else if (state.mode === 'session' && state.session) {
      if (r.layout && r.layout(state) === 'wide') root.className = 'kiosk__content kiosk__content--single';
      append(root, r.session(state.view || {}, state));
    } else {
      append(root, r.idle(state.view || {}, state));
    }

    var s2 = state.session;
    if (state.mode === 'session' && s2) {
      sessionTotal = Math.max(1, s2.totalMs || 10000);
      sessionDeadline = Date.now() + (s2.remainingMs || 0);
      timerEl.hidden = false;
      secondsEl.hidden = false;
      doneBtn.hidden = false;
      doneBtn.disabled = !!s2.busy;
      // Real logins (face, QR code, palm) are not labelled; only a dry-run test login is.
      methodEl.hidden = s2.loginMethod !== 'test';
      methodEl.textContent = tr('Test login');
    } else {
      sessionDeadline = 0;
      timerEl.hidden = true;
      secondsEl.hidden = true;
      doneBtn.hidden = true;
      methodEl.hidden = true;
    }
    syncConfirm(s2 && state.mode === 'session' ? s2.pending : null);
    if (assignDlg && assignDlg.open && !(state.mode === 'session' && s2 && s2.adminMode && !s2.pending)) assignDlg.close();
    renderOthers(state.mode === 'session' && s2 && !s2.loggedOut ? (s2.otherLockers || []) : []);

    if (helpState) {
      helpState.textContent = r && r.help ? (tr(r.help(state)) || '') : '';
    }
    root.querySelectorAll(SCROLLERS).forEach(function (el, i) {
      var k = el.className + '#' + i;
      if (scrolled[k]) el.scrollTop = scrolled[k];
    });
    pagers(root);
    markOverflow();
  }

  /* Scrolling lists get big ▲ / ▼ buttons (one page per tap) next to them: the kiosk touchscreen (Nedap EW107BD)
     may not swipe well. The buttons show only when the list does not fit; the list can still be swiped. */
  var SCROLLERS = '.kiosk__admin-list, .kiosk__picklist-rows, .kiosk__claim-grid';
  function pager(el) {
    var wrap = el.parentNode;
    if (!wrap || !wrap.classList.contains('kiosk__scroll')) {
      wrap = h('div', { class: 'kiosk__scroll' });
      el.parentNode.insertBefore(wrap, el);
      wrap.appendChild(el);
      var up = h('button', { type: 'button', class: 'btn btn--secondary kiosk__scroll-btn', 'aria-label': 'Previous page' }, icon('arrow-up'));
      var down = h('button', { type: 'button', class: 'btn btn--secondary kiosk__scroll-btn', 'aria-label': 'Next page' }, icon('arrow-down'));
      var label = h('span', { class: 'label-mono kiosk__scroll-page' });
      var nav = h('div', { class: 'kiosk__scroll-nav' }, up, label, down);
      nav.hidden = true;
      wrap.appendChild(nav);
      function step(dir) {
        // A page = the visible height minus a bit, so the last row stays in view as a reference.
        el.scrollTop = el.scrollTop + dir * Math.max(40, el.clientHeight - 24);
        update();
      }
      up.addEventListener('click', function () { step(-1); });
      down.addEventListener('click', function () { step(1); });
      el.addEventListener('scroll', function () { update(); }, { passive: true });
      function update() {
        var over = el.scrollHeight > el.clientHeight + 2;
        if (nav.hidden === over) { nav.hidden = !over; if (over) return requestAnimationFrame(update); } // the buttons take width: measure again
        if (!over) return;
        var pages = Math.max(1, Math.ceil((el.scrollHeight - 2) / Math.max(1, el.clientHeight - 24)));
        var atEnd = el.scrollTop + el.clientHeight >= el.scrollHeight - 2;
        var page = atEnd ? pages : Math.min(pages, Math.floor(el.scrollTop / Math.max(1, el.clientHeight - 24)) + 1);
        label.textContent = page + '/' + pages;
        up.disabled = el.scrollTop <= 1;
        down.disabled = atEnd;
      }
      wrap._update = update;
    }
    requestAnimationFrame(wrap._update);
  }
  function pagers(scope, selector) {
    scope.querySelectorAll(selector || SCROLLERS).forEach(pager);
  }

  /* Layout check for the 1024 x 600 rule: marks <body data-overflow="yes"> when something is cut off. */
  function markOverflow() {
    var bad = false;
    root.querySelectorAll('.kiosk__main, .kiosk__side').forEach(function (col) {
      var box = col.getBoundingClientRect();
      col.querySelectorAll('*').forEach(function (el) {
        if (el.closest('.kiosk__admin-list, .kiosk__picklist-rows, .kiosk__claim-grid')) return; // these lists scroll on purpose
        var r = el.getBoundingClientRect();
        if (r.bottom > box.bottom + 1 || r.right > box.right + 1) bad = true;
      });
    });
    document.body.dataset.overflow = bad ? 'yes' : 'no';
  }

  function tick() {
    var now = new Date();
    // Live "in N s" texts (e.g. "Unlocking in 3 s"): elements with data-deadline (epoch ms) and data-template.
    root.querySelectorAll('[data-deadline]').forEach(function (el) {
      var left = Math.max(0, Number(el.dataset.deadline) - Date.now());
      el.textContent = el.dataset.template.replace('{s}', String(Math.ceil(left / 1000))); // data-template is translated
    });
    var clock = document.getElementById('kiosk-clock');
    if (clock) clock.textContent = now.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    if (sessionDeadline) {
      var left = Math.max(0, sessionDeadline - Date.now());
      timerFill.style.transform = 'scaleX(' + (left / sessionTotal) + ')';
      secondsEl.textContent = Math.ceil(left / 1000) + ' s';
      if (left === 0 && !state.preview) {
        // The server will push idle; render it locally too in case the push is late.
        sessionDeadline = 0;
        refresh();
      }
    }
  }

  function setStatus(live) {
    statusEl.className = live ? 'badge' : 'badge badge--negative';
    statusEl.textContent = tr(live ? 'Live' : 'Offline');
  }

  function refresh() {
    if (state.preview) return;
    fetch('/controller/' + encodeURIComponent(window.__INFOPOINT_ID__) + '/state', { cache: 'no-store' })
      .then(function (r) { return r.json(); })
      .then(render)
      .catch(function () { setStatus(false); });
  }

  function connect() {
    if (state.preview || !window.EventSource) return;
    var es = new EventSource('/controller/' + encodeURIComponent(window.__INFOPOINT_ID__) + '/events');
    es.onopen = function () { setStatus(true); };
    es.onmessage = function (e) {
      setStatus(true);
      try { render(JSON.parse(e.data)); } catch (err) { /* ignore a malformed frame */ }
    };
    es.onerror = function () { setStatus(false); /* EventSource reconnects by itself */ };
  }

  function base() { return '/controller/' + encodeURIComponent(window.__INFOPOINT_ID__); }

  doneBtn.addEventListener('click', function () {
    if (state.preview || !state.session) { return; }
    fetch(base() + '/logout?sessionId=' + encodeURIComponent(state.session.sessionId), { method: 'POST' })
      .finally(refresh);
  });

  /* Button press → server. The page sends only the action, the session id and (picker) the locker name. */
  function act(action, locker, carrier) {
    if (state.preview || !state.session) return;
    var url = base() + '/action/' + encodeURIComponent(action) + '?sessionId=' + encodeURIComponent(state.session.sessionId)
      + (locker ? '&locker=' + encodeURIComponent(locker) : '')
      + (carrier ? '&carrier=' + encodeURIComponent(carrier) : '');
    root.querySelectorAll('button').forEach(function (b) { b.disabled = true; });
    fetch(url, { method: 'POST' }).finally(refresh);
  }

  /* The confirmation modal follows the server state (pending), so a push never loses it. */
  var CONFIRM_TEXT = {
    release: 'Release bike lock {locker}? It opens first so you can take your bike out, then it is no longer yours.',
    take: 'Take bike lock {locker}? It will be assigned to you and unlocked right away.'
  };
  function syncConfirm(pending) {
    if (!confirmDlg) return;
    if (pending) {
      // Superadmin confirmations carry their own explanation from the server.
      confirmText.textContent = pending.text ? tr(pending.text) : fill(tr(CONFIRM_TEXT[pending.kind] || 'Confirm?'), { locker: pending.locker });
      confirmTitle.textContent = tr(pending.title || 'Please confirm');
      confirmYes.textContent = tr(pending.confirmLabel || 'Confirm');
      confirmDlg.dataset.kind = pending.kind;
      if (!confirmDlg.open) confirmDlg.showModal();
    } else if (confirmDlg.open) {
      confirmDlg.close();
    }
  }
  if (confirmDlg) {
    document.getElementById('kiosk-confirm-yes').addEventListener('click', function () { act(confirmDlg.dataset.kind + '-confirm'); });
    document.getElementById('kiosk-confirm-no').addEventListener('click', function () { act('cancel'); });
    confirmDlg.addEventListener('cancel', function (e) { e.preventDefault(); act('cancel'); }); // Escape = Cancel
  }

  /* Superadmin / maintenance list (AEOS role Maintainer), shared by the screen types.
     opts: { mode: 'Superadmin mode', noun: 'lock', assign: false } */
  // Dense grids: "120d 13h 0m" → "120d", "3h 37m" stays (long values pushed the locker name onto two lines).
  function shortDuration(d) {
    var parts = String(d).split(' ');
    return /d$/.test(parts[0]) ? parts[0] : parts.slice(0, 2).join(' ');
  }

  ui.admin = function (v, se, opts) {
    opts = opts || {};
    var noun = opts.noun || 'lock';
    var list = h('div', { class: 'kiosk__admin-list' + (opts.dense ? ' kiosk__admin-list--dense' : ''), role: 'list' },
      v.lockers.map(function (l) {
        var b = h('button', {
          type: 'button', role: 'listitem',
          class: 'kiosk__admin-lock' + (l.free ? ' kiosk__admin-lock--free' : '') + (v.selected && v.selected.name === l.name ? ' is-selected' : ''),
          'aria-pressed': v.selected && v.selected.name === l.name ? 'true' : 'false'
        },
          h('span', { class: 'kiosk__admin-name', text: l.name }),
          h('span', { class: 'kiosk__admin-holder', text: (l.free ? 'Free' : l.shared ? 'Shared' : l.holder) + (opts.sizes && l.size ? ' \u00b7 ' + l.size : '') }),
          l.duration ? h('span', { class: 'label-mono', text: opts.dense ? shortDuration(l.duration) : l.duration }) : null);
        b.addEventListener('click', function () { act('admin-select', l.name); });
        return b;
      }));

    var main = h('div', { class: 'kiosk__main kiosk__admin' },
      h('div', { class: 'cluster kiosk__admin-head' },
        h('span', { class: 'badge badge--warning', text: opts.mode || 'Superadmin mode' }),
        h('span', { class: 'label-mono', text: v.free + ' of ' + v.total + ' free' })),
      list);

    var r = se.adminResult;
    var done = { released: '{locker} is released.', unlocked: '{locker} is unlocked.', assigned: '{locker} is assigned.' };
    var note = r ? ui.alert(r.success ? 'positive' : 'negative', r.success ? 'circle-check' : 'circle-alert',
      r.success ? [fill(tr(done[r.kind] || '{locker} is done.'), { locker: r.locker }),
                   r.dryRun ? tr('(dry run)') : null,
                   r.kind === 'assigned' ? tr('Tap Unlock to put the ' + (opts.noun2 || 'delivery') + ' in.') : null].filter(Boolean).join(' ')
        : (r.message || 'Something went wrong.')) : null;
    var exit = ui.actionButton('Exit ' + (opts.mode || 'Superadmin mode').replace(/ mode$/, '').toLowerCase(), 'admin-exit', null, 'ghost', 'arrow-left');
    var side;
    if (v.selected) {
      var l = v.selected;
      var assignBtn = null;
      if (l.free && opts.assign) {
        assignBtn = h('button', { class: 'btn btn--lg btn--secondary', type: 'button' }, icon('user-check', 'icon--lg'), 'Assign');
        assignBtn.addEventListener('click', function () { openAssign(l.name); });
        if (se.busy) assignBtn.disabled = true;
      }
      side = h('div', { class: 'kiosk__side card stack' },
        ui.eyebrow('Selected ' + noun),
        h('span', { class: 'kiosk__number', text: l.name }),
        h('span', { class: 'kiosk__lede', text: l.free ? 'Free' : l.holder }),
        (function () {
          // One line: size (parcel lockers) · since · how long.
          var meta = [];
          if (opts.sizes && l.size) meta.push(SIZE[l.size] || l.size);
          if (l.since) meta.push('since ' + l.since, l.duration);
          return meta.length ? h('span', { class: 'label-mono', text: meta.join(' \u00b7 ') }) : null;
        })(),
        note,
        h('div', { class: 'kiosk__actions' },
          ui.actionButton('Unlock', 'admin-unlock-request', l.name, null, 'lock-open'),
          // Shared lockers have no holder: Unlock only.
          l.free || l.shared ? assignBtn : ui.actionButton('Release', 'admin-release-request', l.name, 'secondary')),
        exit);
    } else {
      side = h('div', { class: 'kiosk__side card stack' },
        ui.eyebrow(opts.mode || 'Superadmin mode'),
        ui.lede(opts.assign ? 'Tap a ' + noun + ' to unlock, release or assign it.' : 'Tap a ' + noun + ' to unlock or release it.'),
        note,
        exit);
    }
    return [main, side];
  };

  var SIZE = { S: 'Small', M: 'Medium', L: 'Large', XL: 'Extra large' };

  /* Claim a locker (cloak room, personal lockers): the free lockers, one button each; tapping one asks to confirm.
     v: { freeLockers: [name], free, total } */
  ui.claimPick = function (v, se) {
    return h('div', { class: 'kiosk__main kiosk__claim' },
      h('div', { class: 'stack stack--tight' },
        ui.eyebrow('Claim a locker'),
        h('h2', { class: 'kiosk__picklist-title', text: 'Choose a free locker' }),
        ui.lede(tr('It will be assigned to you and unlocked right away.') + (v.freeLockers.length > 24 ? ' ' + tr('Tap ▼ for more.') : ''))),
      h('div', { class: 'kiosk__claim-grid', role: 'group', 'aria-label': 'Free lockers' },
        v.freeLockers.map(function (n) {
          var b = h('button', { class: 'kiosk__lock kiosk__lock--free', type: 'button', 'aria-label': n + ', free' }, icon('lock-open'), h('span', { text: n }));
          b.addEventListener('click', function () { act('claim-request', n); });
          if (se.busy) b.disabled = true;
          return b;
        })),
      h('div', { class: 'cluster' },
        ui.actionButton('Back', 'claim-back', null, 'ghost', 'arrow-left'),
        h('span', { class: 'label-mono', text: v.free + ' of ' + v.total + ' free' })));
  };

  /* Courier pickup screens (food, parcels): one renderer, configured per type.
     o: { noun: 'food' | 'parcel', glyph, idleTitle, idleLede, sizes: bool, help: { ... } } */
  ui.courierScreen = function (o) {
    var parcel = o.noun === 'parcel';
    function yourThing(lockers) {
      if (parcel) return lockers.length > 1 ? 'Your parcels are in lockers ' + lockers.join(', ') + '.' : 'Your parcel is in locker ' + lockers[0] + '.';
      return lockers.length > 1 ? 'Your food is in lockers ' + lockers.join(', ') + '.' : 'Your food is in locker ' + lockers[0] + '.';
    }
    function sideFree(v) {
      if (o.sizes && v.sizes && v.sizes.length) {
        return h('div', { class: 'kiosk__side card stack' }, ui.eyebrow('Free lockers'),
          h('div', { class: 'kiosk__metrics' }, v.sizes.map(function (x) { return ui.metric(x.label, x.free, 'of ' + x.total + ' free'); })));
      }
      return h('div', { class: 'kiosk__side card stack' }, ui.metric('Free ' + o.noun + ' lockers', v.free, 'of ' + v.total));
    }
    var take = parcel ? 'Take your parcel' : 'Take your food';
    var RESULT = { 'picked-up': 'Locker {locker} is open. ' + take, 'picked-up-not-released': 'Locker {locker} is open. ' + take };
    return {
      idle: function (v) {
        return [h('div', { class: 'kiosk__main' }, ui.glyph(o.glyph), ui.hero(o.idleTitle), ui.lede(o.idleLede)), sideFree(v)];
      },
      session: function (v, s) {
        var se = s.session;
        if (v.situation === 'admin') return ui.admin(v, se, { mode: 'Maintenance mode', noun: 'locker', assign: true, dense: true, sizes: o.sizes, noun2: o.noun });

        // After the automatic unlock + release (or an error): status, then the automatic log out.
        if (se.result) {
          var r = se.result;
          var main = ui.result(se, RESULT);
          if (r.success) main.insertBefore(ui.lede(r.kind === 'picked-up-not-released' ? (r.message || '') : 'Please close the door when done. The locker is now free.'), main.lastChild);
          return [main, h('div', { class: 'kiosk__side card stack' }, ui.eyebrow(r.locker.indexOf(',') > 0 ? 'Your lockers' : 'Your locker'),
            h('span', { class: 'kiosk__number', text: r.locker }))];
        }

        // Several parcels: the list, each with since when and its own Unlock (which also releases it).
        if (v.situation === 'pick-list') {
          var left = v.lockers.filter(function (l) { return !l.opened; }).length;
          var n = v.note;
          var noteEl = n ? ui.alert(n.success ? 'positive' : 'negative', n.success ? 'circle-check' : 'circle-alert',
            n.success ? tr(n.message || n.locker + ' is open. Take your parcel and close the door.') + (n.dryRun ? ' ' + tr('(dry run)') : '') : (n.message || 'Something went wrong.')) : null;
          return [h('div', { class: 'kiosk__main kiosk__picklist' },
            h('div', { class: 'stack stack--tight' },
              h('h2', { class: 'kiosk__picklist-title', text: (se.firstName ? 'Hi ' + se.firstName + ', you' : 'You') + ' have ' + v.lockers.length + ' parcels waiting' }),
              ui.lede(tr(left < v.lockers.length ? 'Unlock them one by one (' + left + ' left).' : 'Unlock them one by one.') + (v.lockers.length > 3 ? ' ' + tr('Tap ▼ for more.') : ''))),
            noteEl,
            h('div', { class: 'kiosk__picklist-rows', role: 'list' }, v.lockers.map(function (l) {
              return h('div', { class: 'kiosk__picklist-row' + (l.opened ? ' is-done' : ''), role: 'listitem' },
                h('span', { class: 'kiosk__picklist-name', text: l.name }),
                h('span', { class: 'kiosk__picklist-meta' },
                  h('span', { class: 'label-mono', text: SIZE[l.size] || l.size || '' }),
                  h('span', { class: 'label-spec', text: l.since ? 'since ' + l.since + (l.duration ? ' \u00b7 ' + l.duration : '') : '' })),
                l.opened
                  ? h('span', { class: 'badge', text: 'Opened' })
                  : ui.actionButton('Unlock', 'pickup-one', l.name, null, 'lock-open'));
            })))];
        }

        if (v.situation === 'pickup') {
          var deadline = Date.now() + (se.pickupInMs || 0);
          var many = v.lockers.length > 1;
          var tpl = se.busy ? 'Unlocking\u2026' : (many ? 'They will be unlocked in {s} s' : 'It will be unlocked in {s} s');
          var counter = h('p', { class: 'kiosk__result-status', 'data-deadline': String(deadline), 'data-template': tpl });
          counter.textContent = tpl.replace('{s}', String(Math.ceil((se.pickupInMs || 0) / 1000)));
          return [
            h('div', { class: 'kiosk__main' },
              ui.eyebrow('Welcome'), ui.welcome(se), ui.lede(yourThing(v.lockers)), counter,
              h('span', { class: 'label-spec', text: 'Then ' + (many ? 'they are' : 'it is') + ' released and you are logged out after ' + Math.round((se.totalMs || 10000) / 1000) + ' s.' })),
            h('div', { class: 'kiosk__side card stack' },
              ui.eyebrow(many ? 'Your lockers' : 'Your locker'),
              v.lockers.map(function (n) { return h('span', { class: many ? 'kiosk__number kiosk__number--sm' : 'kiosk__number', text: n }); }))
          ];
        }

        // No locker of this kind for this person.
        var nodes = [
          h('div', { class: 'kiosk__main' }, ui.eyebrow('Welcome'), ui.welcome(se),
            ui.alert('neutral', 'info', 'You do not have a courier ' + o.noun + ' locker assigned.')),
          sideFree(v)
        ];
        if (v.superadmin) nodes[0].appendChild(h('div', { class: 'cluster' }, ui.actionButton('Maintenance mode', 'admin-enter', null, 'secondary', 'shield-check')));
        return nodes;
      },
      // The parcel list uses the whole width.
      layout: function (s) {
        return s.mode === 'session' && s.session && !s.session.result && s.view && s.view.situation === 'pick-list' ? 'wide' : null;
      },
      help: function (s) {
        if (s.mode !== 'session') return 'Nobody is logged in.';
        var v = s.view || {}, se = s.session;
        if (v.situation === 'pick-list' && !se.result) return 'Tap Unlock next to a locker to open it. Take the parcel and close the door; the locker is then free.';
        if (v.situation === 'admin') return 'Maintenance mode: tap a locker. Assigned: Unlock or Release. Free: Unlock or Assign. Each action asks for confirmation.';
        if (se.result) return se.result.success ? take + '. You will be logged out in a few seconds.' : (se.result.message || 'Something went wrong.');
        if (v.situation === 'pickup') return 'Your locker opens in a few seconds.';
        return 'You do not have a courier ' + o.noun + ' locker assigned.';
      }
    };
  };

  /* Maintenance "Assign": on-screen keyboard + autocomplete over the registered AEOS people. Lives in a dialog, so the
     server pushes (which redraw the screen) never wipe what is typed. Picking a person → the server's confirmation. */
  var assignDlg = document.getElementById('kiosk-assign');
  var assignLocker = null;
  var assignText = '';
  var assignSeq = 0;
  function openAssign(locker) {
    if (!assignDlg) return;
    assignLocker = locker;
    assignText = '';
    document.getElementById('kiosk-assign-title').textContent = tr('Assign ' + locker + ' to');
    assignUpdate();
    if (!assignDlg.open) assignDlg.showModal();
  }
  /* Suggestions: 6 per page (3 x 2). With more, the 6th cell is ◀ page ▶, tapped instead of scrolling. */
  var PEOPLE_PAGE = 6;
  function showPeople(list, page) {
    var out = document.getElementById('kiosk-assign-people');
    out.replaceChildren();
    if (!list.length) { out.appendChild(h('span', { class: 'label-spec', text: 'Nobody found.' })); return; }
    var per = list.length > PEOPLE_PAGE ? PEOPLE_PAGE - 1 : PEOPLE_PAGE;
    var pages = Math.ceil(list.length / per);
    page = Math.max(0, Math.min(page, pages - 1));
    list.slice(page * per, page * per + per).forEach(function (p) {
      // Name + e-mail: one person can have several AEOS accounts with the same name.
      var b = h('button', { class: 'btn btn--secondary kiosk__person', type: 'button' },
        h('span', { class: 'kiosk__person-name', text: p.name }),
        h('span', { class: 'kiosk__person-mail', text: p.email || 'no e-mail' }));
      b.addEventListener('click', function () {
        if (state.preview) return;
        assignDlg.close(); act('admin-assign-request', assignLocker, p.carrierId);
      });
      out.appendChild(b);
    });
    if (pages > 1) {
      var prev = h('button', { type: 'button', class: 'btn btn--secondary kiosk__scroll-btn', 'aria-label': 'Previous page' }, icon('arrow-left'));
      var next = h('button', { type: 'button', class: 'btn btn--secondary kiosk__scroll-btn', 'aria-label': 'Next page' }, icon('arrow-right'));
      prev.disabled = page === 0;
      next.disabled = page === pages - 1;
      prev.addEventListener('click', function () { showPeople(list, page - 1); });
      next.addEventListener('click', function () { showPeople(list, page + 1); });
      out.appendChild(h('div', { class: 'kiosk__people-nav' }, prev, h('span', { class: 'label-mono', text: (page + 1) + '/' + pages }), next));
    }
  }
  function assignUpdate() {
    var shown = document.getElementById('kiosk-assign-input');
    shown.textContent = assignText || tr('Type a name');
    shown.classList.toggle('is-empty', !assignText);
    var out = document.getElementById('kiosk-assign-people');
    var seq = ++assignSeq;
    if (assignText.replace(/\s/g, '').length < 2) {
      out.replaceChildren(h('span', { class: 'label-spec', text: 'Type at least 2 letters of the name or e-mail.' }));
      return;
    }
    if (state.preview) {
      // Fictional people; more than one page, so the ◀ ▶ buttons show.
      showPeople([['Petra Fiction', 'petra.fiction@example.com'], ['Petra Fiction', 'p.fiction.contractor@example.com'], ['Peter Sample', null],
        ['Pavol Example', 'pavol.example@example.com'], ['Penelope Demo', 'penelope.demo@example.com'], ['Pedro Placeholder', 'pedro.placeholder@example.com'],
        ['Petr Mock', 'petr.mock@example.com'], ['Perla Test', null]].map(function (n, i) { return { carrierId: -1 - i, name: n[0], email: n[1] }; }), 0);
      return;
    }
    fetch(base() + '/admin/people?sessionId=' + encodeURIComponent(state.session.sessionId) + '&q=' + encodeURIComponent(assignText), { cache: 'no-store' })
      .then(function (r) { return r.ok ? r.json() : []; })
      .then(function (list) {
        if (seq !== assignSeq) return; // a newer search is on its way
        showPeople(list, 0);
      })
      .catch(function () { /* keep the last list */ });
  }
  if (assignDlg) {
    var rows = ['QWERTYUIOP', 'ASDFGHJKL', 'ZXCVBNM'];
    var kb = document.getElementById('kiosk-assign-keys');
    rows.forEach(function (row) {
      kb.appendChild(h('div', { class: 'kiosk__keys-row' }, row.split('').map(function (k) {
        var b = h('button', { class: 'kiosk__key', type: 'button', text: k });
        b.addEventListener('click', function () { assignText += k.toLowerCase(); assignUpdate(); });
        return b;
      })));
    });
    var space = h('button', { class: 'kiosk__key kiosk__key--wide', type: 'button', text: 'Space' });
    space.addEventListener('click', function () { if (assignText && !/ $/.test(assignText)) { assignText += ' '; assignUpdate(); } });
    var back = h('button', { class: 'kiosk__key', type: 'button', 'aria-label': 'Delete' }, icon('arrow-left'));
    back.addEventListener('click', function () { assignText = assignText.slice(0, -1); assignUpdate(); });
    var clear = h('button', { class: 'kiosk__key', type: 'button', text: 'Clear' });
    clear.addEventListener('click', function () { assignText = ''; assignUpdate(); });
    kb.appendChild(h('div', { class: 'kiosk__keys-row' }, clear, space, back));
    // A real keyboard works too (desk testing).
    assignDlg.addEventListener('keydown', function (e) {
      if (e.key.length === 1 && /[\p{L} ]/u.test(e.key)) { assignText += e.key.toLowerCase(); assignUpdate(); e.preventDefault(); }
      else if (e.key === 'Backspace') { assignText = assignText.slice(0, -1); assignUpdate(); e.preventDefault(); }
    });
  }

  /* Your other lockers: footer icons for the person's lockers of OTHER screen types (never this controller's own type).
     Tapping one opens a small popup that closes itself after state.otherLockersPopupMs (or with Close). Client-only. */
  var OTHER = {
    bikeLocks: { icon: 'bike', title: 'Your bike lock',
      line: function (l) { return 'Your bike lock is ' + l.name + ' at ' + l.place + '.'; } },
    courierDeliveryMail: { icon: 'package', title: 'A delivery for you', attention: true,
      line: function (l) { return 'A parcel for you is waiting in locker ' + l.name + ' (' + l.place + ').'; } },
    courierDeliveryFood: { icon: 'hamburger', title: 'Your food is here', attention: true,
      line: function (l) { return 'Your food is waiting in locker ' + l.name + ' (' + l.place + ').'; } },
    commonLocker: { icon: 'lock', title: 'Your locker',
      line: function (l) { return 'Your locker is ' + l.name + ' (' + l.place + ').'; } },
    personalLocker: { icon: 'lock', title: 'Your personal locker',
      line: function (l) { return 'Your personal locker is ' + l.name + ' (' + l.place + ').'; } },
    cloakRoom: { icon: 'shirt', title: 'Your cloak room locker',
      line: function (l) { return 'Your cloak room locker is ' + l.name + ' (' + l.place + ').'; } }
  };
  var othersEl = document.getElementById('kiosk-others');
  var otherDlg = document.getElementById('kiosk-other');
  var otherLeft = document.getElementById('kiosk-other-left');
  var otherTimer = 0;
  var otherDeadline = 0;
  var othersKey = '';

  function renderOthers(list) {
    if (!othersEl || !otherDlg) return; // page from an older build without the footer slot
    var key = JSON.stringify(list);
    if (key === othersKey) return; // pushes arrive often; keep the buttons (and focus) when nothing changed
    othersKey = key;
    othersEl.replaceChildren();
    othersEl.hidden = list.length === 0;
    if (list.length === 0 && otherDlg.open) otherDlg.close();
    list.forEach(function (o) {
      var t = OTHER[o.type];
      if (!t || !o.lockers || !o.lockers.length) return;
      // Deliveries waiting (parcel, food) pulse slowly to catch the eye; the other types stay still.
      var b = h('button', { class: 'btn btn--secondary kiosk__other-btn' + (t.attention ? ' kiosk__other-btn--attention' : ''), type: 'button', 'aria-label': t.title + ': details' },
        icon(t.icon, 'icon--lg'),
        o.lockers.length > 1 ? h('span', { class: 'kiosk__other-count', text: String(o.lockers.length) }) : null);
      b.addEventListener('click', function () { openOther(o); });
      othersEl.appendChild(b);
    });
  }

  function openOther(o, keepOpen) {
    var t = OTHER[o.type];
    var title = document.getElementById('kiosk-other-title');
    title.replaceChildren(icon(t.icon, 'icon--lg'), t.title);
    var body = document.getElementById('kiosk-other-body');
    body.replaceChildren();
    o.lockers.forEach(function (l) {
      var meta = [];
      if (l.since) meta.push('since ' + l.since);
      if (l.duration) meta.push(l.duration);
      append(body, h('div', { class: 'stack stack--tight' },
        h('p', { class: 'kiosk__lede', text: t.line(l) }),
        meta.length ? h('span', { class: 'label-spec', text: meta.join(' · ') }) : null));
    });
    clearInterval(otherTimer);
    if (!otherDlg.open) otherDlg.showModal();
    pagers(otherDlg, '.dialog__body');
    if (keepOpen) { otherLeft.textContent = ''; return; }
    otherDeadline = Date.now() + Math.max(1000, state.otherLockersPopupMs || 5000);
    var step = function () {
      var left = otherDeadline - Date.now();
      if (left <= 0) { if (otherDlg.open) otherDlg.close(); return; }
      otherLeft.textContent = tr('Closes in ' + Math.ceil(left / 1000) + ' s');
    };
    step();
    otherTimer = setInterval(step, 200);
  }
  if (otherDlg) otherDlg.addEventListener('close', function () { clearInterval(otherTimer); otherLeft.textContent = ''; });

  /* Dry run test panel (rendered by the server only when DryRun=true). */
  var testOut = document.getElementById('kiosk-test-result');
  function testCall(path, method) {
    return fetch(base() + '/test/' + path, { method: method || 'POST' })
      .then(function (r) { return r.json().catch(function () { return {}; }); });
  }
  function testLogin(query) {
    testCall('login?' + query).then(function (j) {
      testOut.textContent = j.error ? j.error : j.ignored ? 'Ignored: someone is logged in (session lock). Log out first.'
        : 'Logged in as ' + j.name + '.' + (j.seeded && j.seeded.length ? ' Dry run: gave them ' + j.seeded.join(', ') + '.' : '');
      if (!j.error && !j.ignored) { var d = document.getElementById('kiosk-test'); if (d) d.close(); }
    });
  }
  document.querySelectorAll('[data-test-login]').forEach(function (b) {
    b.addEventListener('click', function () { testLogin('persona=' + encodeURIComponent(b.dataset.testLogin)); });
  });
  var q = document.getElementById('kiosk-test-q');
  if (q) {
    var people = document.getElementById('kiosk-test-people');
    q.addEventListener('input', function () {
      if (q.value.trim().length < 2) { people.replaceChildren(); return; }
      testCall('people?q=' + encodeURIComponent(q.value.trim()), 'GET').then(function (list) {
        people.replaceChildren();
        (list || []).forEach(function (p) {
          var b = h('button', { class: 'btn btn--sm btn--quiet', type: 'button', text: p.name });
          b.addEventListener('click', function () { testLogin('carrierId=' + p.carrierId); });
          people.appendChild(b);
        });
      });
    });
    var failBtn = document.getElementById('kiosk-test-fail');
    var failOn = false;
    failBtn.addEventListener('click', function () {
      testCall('fail-next?on=' + (!failOn)).then(function (j) {
        failOn = !!j.failNext;
        failBtn.textContent = 'Next action fails: ' + (failOn ? 'ON' : 'off');
      });
    });
    var fakeBtn = document.getElementById('kiosk-test-fake');
    var fakeOn = false;
    if (fakeBtn) fakeBtn.addEventListener('click', function () {
      testCall('fake-others?on=' + (!fakeOn)).then(function (j) {
        fakeOn = !!j.fakeOthers;
        fakeBtn.textContent = 'Fake other lockers: ' + (fakeOn ? 'ON' : 'off');
        testOut.textContent = fakeOn ? 'Test logins now show a fake bike / parcel / food locker (not this screen\'s own type).' : '';
      });
    });
    // The toggles are server-side: show their real state, not "off", after a page load.
    testCall('status', 'GET').then(function (j) {
      failOn = !!j.failNext; failBtn.textContent = 'Next action fails: ' + (failOn ? 'ON' : 'off');
      fakeOn = !!j.fakeOthers; if (fakeBtn) fakeBtn.textContent = 'Fake other lockers: ' + (fakeOn ? 'ON' : 'off');
    });
    document.getElementById('kiosk-test-reset').addEventListener('click', function () {
      testCall('reset').then(function () {
        testOut.textContent = 'Dry-run changes reset; everybody logged out.';
        failOn = false; failBtn.textContent = 'Next action fails: off';
        fakeOn = false; if (fakeBtn) fakeBtn.textContent = 'Fake other lockers: off';
        refresh();
      });
    });
  }

  /* Help dialog: <dialog> gives focus trapping, Escape and the backdrop. */
  document.querySelectorAll('[data-dialog-open]').forEach(function (btn) {
    btn.addEventListener('click', function () {
      var d = document.getElementById(btn.getAttribute('data-dialog-open'));
      if (d && typeof d.showModal === 'function') { d.showModal(); pagers(d, '.dialog__body'); }
    });
  });
  document.querySelectorAll('[data-dialog-close]').forEach(function (btn) {
    btn.addEventListener('click', function () { var d = btn.closest('dialog'); if (d) d.close(); });
  });
  document.querySelectorAll('dialog').forEach(function (d) {
    if (d.id === 'kiosk-confirm') return; // must be answered with Confirm / Cancel
    d.addEventListener('click', function (e) {
      var r = d.getBoundingClientRect();
      if (e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom) d.close();
    });
  });

  /* Static texts of the page (header, dialogs, help): data-i18n elements and the screen type's help. The English
     original is kept in data-i18n-src, so switching back and forth always starts from it. */
  function translateStatic() {
    document.querySelectorAll('[data-i18n], #kiosk-help-type h3, #kiosk-help-type p').forEach(function (el) {
      if (!el.dataset.i18nSrc) el.dataset.i18nSrc = el.textContent.trim();
      el.textContent = tr(el.dataset.i18nSrc);
    });
    document.querySelectorAll('[data-i18n-label]').forEach(function (el) {
      if (!el.dataset.i18nLabelSrc) el.dataset.i18nLabelSrc = el.getAttribute('aria-label') || '';
      el.setAttribute('aria-label', tr(el.dataset.i18nLabelSrc));
    });
  }

  var langEl = null;
  function renderLangSwitch() {
    var meta = document.querySelector('.kiosk__meta');
    if (!meta || I18N.languages.length < 2) return;
    if (!langEl) {
      langEl = h('div', { class: 'kiosk__lang', role: 'group', 'aria-label': 'Language' });
      meta.insertBefore(langEl, meta.firstChild);
    }
    langEl.setAttribute('aria-label', tr('Language'));
    langEl.replaceChildren.apply(langEl, I18N.languages.map(function (l) {
      var b = h('button', { type: 'button', class: 'kiosk__lang-btn' + (l.code === lang ? ' is-active' : ''), 'aria-pressed': l.code === lang ? 'true' : 'false', lang: l.code, title: l.name || l.label });
      b.textContent = l.label;
      b.addEventListener('click', function () { setLang(l.code); });
      return b;
    }));
  }

  function setLang(code, quiet) {
    if (!I18N.languages.some(function (l) { return l.code === code; })) code = DEFAULT_LANG;
    lang = code;
    document.documentElement.lang = code;
    translateStatic();
    renderLangSwitch();
    if (otherDlg && otherDlg.open) otherDlg.close();
    if (!quiet) render(state);
    if (state.preview && statusEl) statusEl.textContent = tr('Preview');
    else if (statusEl && /badge--negative/.test(statusEl.className)) statusEl.textContent = tr('Offline');
    else if (statusEl) statusEl.textContent = tr('Live');
  }

  window.Infopoint = {
    h: h,
    icon: icon,
    ui: ui,
    t: function (text) { return tr(text); },
    act: function (a, l, c) { act(a, l, c); },
    openAssign: function (locker) { openAssign(locker); },
    register: function (type, renderer) { renderers[type] = renderer; }
  };

  document.addEventListener('DOMContentLoaded', function () {
    // Previews: ?lang=sk to check a translation.
    var q0 = /[?&]lang=([a-z]{2})/.exec(location.search);
    setLang(q0 ? q0[1] : DEFAULT_LANG, true);
    render(state);
    if (state.preview) {
      statusEl.className = 'badge badge--warning';
      statusEl.textContent = tr('Preview');
      // A frozen countdown, so a preview looks the same every time.
      if (state.mode === 'session') { sessionDeadline = 0; timerFill.style.transform = 'scaleX(0.7)'; secondsEl.textContent = '7 s'; }
    } else {
      connect();
      setInterval(refresh, 60000); // safety net besides the push
    }
    tick();
    setInterval(tick, 250);
    if (state.preview && location.hash === '#help') {
      var d = document.getElementById('kiosk-help');
      if (d) { d.showModal(); pagers(d, '.dialog__body'); }
    }
    if (state.preview && location.hash === '#assign' && assignDlg) {
      openAssign((state.view && state.view.selected && state.view.selected.name) || 'F-105'); assignText = 'pe'; assignUpdate();
    }
    // Preview of the other-lockers popup (kept open for screenshots).
    if (otherDlg && state.preview && location.hash === '#other' && state.session && (state.session.otherLockers || []).length) {
      openOther(state.session.otherLockers[0], true);
    }
  });
})();
