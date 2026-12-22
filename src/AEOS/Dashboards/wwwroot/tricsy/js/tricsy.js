/* ============================================================
   TRICSY — BEHAVIOUR
   No dependencies, no build step. Drop it in with defer and it
   wires itself to whatever is on the page:

     <script src="/js/tricsy.js" defer></script>

   Five things live here, and nothing else belongs:
     1. the light/dark switch
     2. the blueprint node field
     3. the mobile navigation
     4. tabs
     5. small conveniences (dialogs, the footer year)

   The accordion is <details> and the dialog is <dialog>, so both
   work with JavaScript switched off. Keep it that way.
   ============================================================ */

(function () {
  'use strict';

  var root = document.documentElement;
  var reduced = window.matchMedia('(prefers-reduced-motion: reduce)');

  /* ----------------------------------------------------------
     1. THE MODE SWITCH

     Three states, not two: 'light', 'dark', and no attribute at
     all, which follows the operating system. A reader who has
     never touched the button stays in the third state.

     The paint-blocking half of this — reading the stored choice
     before the first frame — is in the inline snippet in <head>.
     Doing it here would flash the wrong mode for one frame.
     ---------------------------------------------------------- */

  var STORE = 'tricsy-theme';

  function currentMode() {
    if (root.dataset.theme) return root.dataset.theme;
    return window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
  }

  function setMode(mode) {
    /* Arm the cross-fade for the length of the switch and no longer.
       Nothing in this system carries a permanent transition, so the
       rest of the time this costs nothing. */
    if (!reduced.matches) {
      root.dataset.switching = '';
      window.setTimeout(function () { delete root.dataset.switching; }, 320);
    }
    root.dataset.theme = mode;
    try { localStorage.setItem(STORE, mode); } catch (e) { /* private mode */ }
    document.querySelectorAll('[data-theme-toggle]').forEach(function (btn) {
      btn.setAttribute('aria-label', mode === 'dark' ? 'Switch to light mode' : 'Switch to dark mode');
    });
  }

  document.querySelectorAll('[data-theme-toggle]').forEach(function (btn) {
    btn.addEventListener('click', function () {
      setMode(currentMode() === 'dark' ? 'light' : 'dark');
    });
  });

  /* ----------------------------------------------------------
     2. THE BLUEPRINT FIELD

     Nodes are placed on the intersections of the CSS grid lines.
     Which node lands where is derived from its own coordinates,
     never from Math.random — the field must be identical on every
     reload, or the page looks different each time it is opened
     and no screenshot can ever be trusted.

     Read the cell size back from CSS rather than hard-coding it,
     so the 768px breakpoint that halves the cell is respected
     without repeating the number here.
     ---------------------------------------------------------- */

  /* A hash of the two coordinates. Deterministic, cheap, and spread
     out enough that neighbouring crossings do not rhyme. */
  function hash(x, y) {
    var h = (x * 374761393 + y * 668265263) ^ 0x5bf03635;
    h = (h ^ (h >>> 13)) * 1274126177;
    return ((h ^ (h >>> 16)) >>> 0) / 4294967296;
  }

  function paintBlueprint(field) {
    var cell = parseInt(getComputedStyle(field).backgroundSize, 10) || 200;
    var w = field.offsetWidth;
    var h = field.offsetHeight;
    if (!w || !h) return;

    var frag = document.createDocumentFragment();
    var sizes = ['--xs', '--sm', '', '--lg'];

    for (var x = 0; x <= w; x += cell) {
      for (var y = 0; y <= h; y += cell) {
        var r = hash(x, y);

        /* Roughly a third of the crossings carry a node at rest. The
           rest stay empty so the field reads as construction and not
           as a table. */
        var ghost = r > 0.34;

        var hit = document.createElement('span');
        hit.className = 'blueprint__hit';
        hit.style.left = x + 'px';
        hit.style.top = y + 'px';

        var node = document.createElement('span');
        var cls = 'blueprint__node';
        var size = sizes[Math.floor(hash(y, x) * sizes.length)];
        if (size) cls += ' blueprint__node' + size;
        /* Solid dots and open rings in about equal measure. */
        if (hash(x + 7, y + 13) > 0.55) cls += ' blueprint__node--solid';
        if (ghost) cls += ' blueprint__node--ghost';
        node.className = cls;

        hit.appendChild(node);
        frag.appendChild(hit);
      }
    }

    field.querySelectorAll('.blueprint__hit').forEach(function (n) { n.remove(); });
    field.insertBefore(frag, field.firstChild);
  }

  var fields = document.querySelectorAll('.blueprint');
  fields.forEach(paintBlueprint);

  /* Repaint when the box changes size, but not on every pixel of a
     drag — the field is a few hundred elements and a resize handler
     that fires sixty times a second would be felt. */
  if (fields.length && 'ResizeObserver' in window) {
    var pending;
    var ro = new ResizeObserver(function (entries) {
      window.clearTimeout(pending);
      pending = window.setTimeout(function () {
        entries.forEach(function (e) { paintBlueprint(e.target); });
      }, 150);
    });
    fields.forEach(function (f) { ro.observe(f); });
  }

  /* ----------------------------------------------------------
     3. MOBILE NAVIGATION

     The panel is hidden with the hidden attribute, so the markup
     itself says whether it is open and CSS needs no second class
     to agree with. aria-expanded carries the same fact to a
     screen reader.
     ---------------------------------------------------------- */

  var toggle = document.querySelector('[data-nav-toggle]');
  var nav = document.getElementById('site-nav');

  if (toggle && nav) {
    var openNav = function (open) {
      nav.hidden = !open;
      toggle.setAttribute('aria-expanded', String(open));
    };

    toggle.addEventListener('click', function () {
      openNav(nav.hidden);
    });

    /* Escape closes it, and so does following a link inside it. */
    document.addEventListener('keydown', function (e) {
      if (e.key === 'Escape' && !nav.hidden) { openNav(false); toggle.focus(); }
    });
    nav.addEventListener('click', function (e) {
      if (e.target.closest('a')) openNav(false);
    });

    /* Crossing the breakpoint upward must clear the hidden attribute,
       or the panel stays gone on a desktop where the toggle no longer
       exists to bring it back. */
    var wide = window.matchMedia('(min-width: 769px)');
    var sync = function () { if (wide.matches) openNav(true); else openNav(false); };
    wide.addEventListener('change', sync);
    sync();
  }

  /* ----------------------------------------------------------
     4. TABS

     Markup contract:
       <div class="tabs" data-tabs>
         <div class="tabs__list" role="tablist">
           <button class="tab" role="tab" aria-controls="p1" aria-selected="true">…</button>
         </div>
         <div class="tabs__panel" id="p1" role="tabpanel">…</div>
       </div>

     Arrow keys move between tabs because a tablist is one stop in
     the tab order, not one stop per tab.
     ---------------------------------------------------------- */

  document.querySelectorAll('[data-tabs]').forEach(function (group) {
    var tabs = Array.prototype.slice.call(group.querySelectorAll('[role="tab"]'));

    function select(tab) {
      tabs.forEach(function (t) {
        var on = t === tab;
        t.setAttribute('aria-selected', String(on));
        t.tabIndex = on ? 0 : -1;
        var panel = document.getElementById(t.getAttribute('aria-controls'));
        if (panel) panel.hidden = !on;
      });
    }

    tabs.forEach(function (tab, i) {
      tab.addEventListener('click', function () { select(tab); });
      tab.addEventListener('keydown', function (e) {
        var next = e.key === 'ArrowRight' ? i + 1 : e.key === 'ArrowLeft' ? i - 1 : -1;
        if (next < 0) return;
        e.preventDefault();
        var t = tabs[(next + tabs.length) % tabs.length];
        t.focus();
        select(t);
      });
    });

    select(group.querySelector('[aria-selected="true"]') || tabs[0]);
  });

  /* ----------------------------------------------------------
     5. DIALOGS AND ODDS AND ENDS

     <dialog> already handles focus trapping, Escape and the
     backdrop. All that is missing is the wiring.
     ---------------------------------------------------------- */

  document.querySelectorAll('[data-dialog-open]').forEach(function (btn) {
    btn.addEventListener('click', function () {
      var d = document.getElementById(btn.getAttribute('data-dialog-open'));
      if (d && typeof d.showModal === 'function') d.showModal();
    });
  });

  document.querySelectorAll('[data-dialog-close]').forEach(function (btn) {
    btn.addEventListener('click', function () {
      var d = btn.closest('dialog');
      if (d) d.close();
    });
  });

  /* Clicking the backdrop closes it. The backdrop is the dialog
     element itself, so the test is whether the click landed outside
     the box the dialog draws. */
  document.querySelectorAll('dialog').forEach(function (d) {
    d.addEventListener('click', function (e) {
      if (e.target !== d) return;
      var r = d.getBoundingClientRect();
      var inside = e.clientX >= r.left && e.clientX <= r.right &&
                   e.clientY >= r.top  && e.clientY <= r.bottom;
      if (!inside) d.close();
    });
  });

  /* The copyright year, so nobody ships a site that says 2026 in
     January of 2027. */
  document.querySelectorAll('[data-year]').forEach(function (el) {
    el.textContent = String(new Date().getFullYear());
  });
})();
