/*
 * Seerr Bridge - client part.
 *
 * Three jobs: a button in the header and side menu, an embedded view under
 * #/seerr, and search suggestions on the search page.
 *
 * Ground rule when touching someone else's UI: do not rebuild what is already
 * there. The buttons are therefore CLONED from an existing button and only
 * relabelled. Jellyfin 12 builds its header with Material UI, whose class names
 * carry a build hash (css-1f20jcn). Copying those leaves an unstyled link in
 * the header after the next Jellyfin update. A clone inherits everything and
 * survives that.
 */
(function () {
  'use strict';

  var ROUTE = '#/seerr';
  var cfg = null;
  var observer = null;
  var searchTimer = null;
  var shownTerm = '';
  var ssoTried = false;

  /* UI strings. English only, regardless of the client's language. */
  var TEXT = { title: "Requests", suggestions: "Available via Seerr", requests: "Request", running: "requesting …", done: "Requested", available: "in your library", requested: "already requested", processing: "being fetched", importing: "Importing …", partial: "partially available", error: "Did not work", open: "Open in Seerr", frameEmpty: "Seerr cannot be shown here. Usually the address is wrong – an http address will not load inside an https page. Currently set:" };

  function t(key) {
    return TEXT[key] || key;
  }

  function baseUrl() {
    try {
      if (window.ApiClient && window.ApiClient.serverAddress) {
        return window.ApiClient.serverAddress();
      }
    } catch (e) { /* ignore */ }
    return '';
  }

  function headerLines() {
    var h = { Accept: 'application/json' };
    try {
      if (window.ApiClient && window.ApiClient.accessToken) {
        var tk = window.ApiClient.accessToken();
        if (tk) { h.Authorization = 'MediaBrowser Token="' + tk + '"'; }
      }
    } catch (e) { /* ignore */ }
    return h;
  }

  function apiFetch(path, options) {
    options = options || {};
    options.headers = Object.assign(headerLines(), options.headers || {});
    return fetch(baseUrl() + path, options).then(function (r) {
      if (!r.ok) { throw new Error('HTTP ' + r.status); }
      return r.json();
    });
  }

  /* ---------------------------------------------------------------- Buttons */

  /* An existing library button in the header - both the template and the
     insertion point. */
  function templateHeader() {
    return document.querySelector(
      'a.MuiButton-root[href^="#/movies"], a.MuiButton-root[href^="#/tv?"],'
      + ' a.MuiButton-root[href^="#/livetv"], a.MuiButton-root[href^="#/home?"]');
  }

  /* Cloud with a down arrow. Same icon in the side menu, there via the
     cloud_download class - it is defined in Jellyfin's stylesheet because the
     client uses it itself. Only such icons can be set via class; made-up names
     would render as an empty box. */
  var SYMBOL = 'M19.35 10.04C18.67 6.59 15.64 4 12 4 9.11 4 6.6 5.64 5.35 8.04 2.34 8.36 0'
    + ' 10.91 0 14c0 3.31 2.69 6 6 6h13c2.76 0 5-2.24 5-5 0-2.64-2.05-4.78-4.65-4.96zM17'
    + ' 13l-5 5-5-5h3V9h4v4h3z';

  /* Button label.

     A text entered in the settings wins - whoever deliberately sets something
     else wants to see it. If the field is empty (default), the English
     default label is used. */
  function label() {
    return (cfg && cfg.label) ? cfg.label : t('title');
  }

  function setHeaderButton() {
    if (!cfg || !cfg.enabled || !cfg.showInHeader) { return; }

    var existing = document.querySelector('a[data-seerr-header]');
    if (existing) {
      // The label can change while running (e.g. settings changed without a
      // reload). Then the button has to follow.
      var expected = label();
      if (existing.textContent.trim() !== expected) {
        Array.prototype.slice.call(existing.childNodes).forEach(function (n) {
          if (n.nodeType === 3) { existing.removeChild(n); }
        });
        existing.appendChild(document.createTextNode(expected));
      }
      return;
    }

    var template = templateHeader();
    if (!template || !template.parentElement) { return; }

    var button = template.cloneNode(true);
    button.setAttribute('href', ROUTE);
    button.setAttribute('data-seerr-header', '1');
    button.removeAttribute('aria-current');

    var path = button.querySelector('svg path');
    if (path) { path.setAttribute('d', SYMBOL); }
    var svg = button.querySelector('svg');
    if (svg) { svg.setAttribute('data-testid', 'SeerrIcon'); }

    // The label is a bare text node after the icon. Remove all text nodes
    // and append our own - that leaves the icon wrapper untouched.
    Array.prototype.slice.call(button.childNodes).forEach(function (n) {
      if (n.nodeType === 3) { button.removeChild(n); }
    });
    button.appendChild(document.createTextNode(label()));

    template.parentElement.appendChild(button);
  }

  function setMenuEntry() {
    if (!cfg || !cfg.enabled || !cfg.showInDrawer) { return; }
    setClassicMenuEntry();
    setModernMenuEntry();
  }

  /* Side menu of the classic layout. */
  function setClassicMenuEntry() {
    var existing = document.querySelector('a[data-seerr-menu]');
    if (existing) {
      var text = existing.querySelector('.navMenuOptionText');
      if (text && text.textContent !== label()) {
        text.textContent = label();
      }
      return;
    }

    var list = document.querySelector('.libraryMenuOptions');
    var template = list && list.querySelector('a.lnkMediaFolder');
    if (!list || !template) { return; }

    var entry = template.cloneNode(true);
    entry.setAttribute('href', ROUTE);
    entry.setAttribute('data-seerr-menu', '1');
    entry.removeAttribute('data-itemid');

    var symbol = entry.querySelector('.navMenuOptionIcon');
    if (symbol) {
      // Jellyfin sets the icon via the class, not via the content.
      symbol.className = 'material-icons navMenuOptionIcon cloud_download';
    }
    var text = entry.querySelector('.navMenuOptionText');
    if (text) { text.textContent = label(); }

    list.appendChild(entry);
  }

  /* Side menu of the modern layout: phones, small windows and the Jellyfin
     phone apps, which show this same web client. It only exists below the
     width at which the header has room for the library buttons.

     The entry goes below the libraries, or below Home and Favorites for
     somebody who cannot see any library. */
  function setModernMenuEntry() {
    var list = document.querySelector('.MuiDrawer-paper ul[aria-labelledby="libraries-subheader"]');
    if (!list) {
      var favorites = document.querySelector('.MuiDrawer-paper a[href="#/home?tab=1"]');
      list = favorites && favorites.closest('ul');
    }
    var existing = document.querySelector('li[data-seerr-drawer]');
    if (!list) { return; }

    if (!existing) {
      var links = list.querySelectorAll('li a.MuiListItemButton-root');
      var template = links.length && links[links.length - 1].closest('li');
      if (!template) { return; }

      existing = template.cloneNode(true);
      existing.setAttribute('data-seerr-drawer', '1');
      var link = existing.querySelector('a');
      link.setAttribute('href', ROUTE);
      link.classList.remove('Mui-selected', 'Mui-focusVisible');
      link.removeAttribute('aria-current');

      // A tap in progress on the template must not be copied along.
      var ripple = existing.querySelector('.MuiTouchRipple-root');
      if (ripple) { ripple.textContent = ''; }

      var svg = existing.querySelector('svg');
      if (svg) {
        var path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d', SYMBOL);
        svg.textContent = '';
        svg.appendChild(path);
        svg.setAttribute('data-testid', 'SeerrIcon');
      }
    }

    var name = existing.querySelector('.MuiListItemText-primary');
    if (name && name.textContent !== label()) { name.textContent = label(); }

    // Also moves the entry when the libraries arrive later than the menu, or
    // when Jellyfin adds one below it. Untouched otherwise: every change here
    // would wake the observer again.
    if (list.lastElementChild !== existing) { list.appendChild(existing); }
  }

  /* ---------------------------------------------------------- Embedded view */

  /* Jellyfin 12 keeps the classic header in the page, empty and zero pixels
     high, next to the one that is shown. The first one with a height counts. */
  function headerHeight() {
    var headers = document.querySelectorAll('header.MuiAppBar-root, .skinHeader');
    for (var i = 0; i < headers.length; i++) {
      var h = Math.round(headers[i].getBoundingClientRect().height);
      if (h > 0) { return h; }
    }
    return 56;
  }

  /* Which path inside Seerr should be shown?

     Passed as a parameter in the address: #/seerr?target=%2Fmovie%2F1234
     Only paths are accepted, no full URLs - otherwise a planted link could
     open a foreign page in the frame that then looks like part of Jellyfin. */
  function targetFromHash() {
    var h = location.hash || '';
    var i = h.indexOf('?');
    if (i < 0) { return '/'; }
    var z = '';
    try {
      var q = new URLSearchParams(h.slice(i + 1));
      // 'ziel' is the parameter name links used before 1.5.2.0.
      z = q.get('target') || q.get('ziel') || '';
    } catch (e) { z = ''; }
    if (!z || z.charAt(0) !== '/' || z.charAt(1) === '/') { return '/'; }
    return z;
  }

  function showView() {
    var target = targetFromHash();
    var existing = document.getElementById('seerrView');
    if (existing) {
      existing.style.top = headerHeight() + 'px';
      // When jumping from one result to the next the frame stays and only
      // gets a new address - faster than rebuilding it, and it keeps the
      // sign-in.
      var f = existing.querySelector('iframe');
      if (f && f.getAttribute('data-target') !== target) {
        f.setAttribute('data-target', target);
        f.src = cfg.url + target;
      }
      return;
    }

    var wrapper = document.createElement('div');
    wrapper.id = 'seerrView';
    wrapper.className = 'sb-view';
    wrapper.style.top = headerHeight() + 'px';

    var frame = document.createElement('iframe');
    frame.className = 'sb-frame';
    frame.setAttribute('title', 'Seerr');
    // allow-same-origin is needed so Seerr keeps its session; without it
    // the frame would be signed out on every visit.
    frame.setAttribute('allow', 'fullscreen');
    frame.setAttribute('data-target', target);

    // If the frame stays empty, the cause is almost always the address: the
    // browser silently blocks an http page inside an https page, and a
    // LAN-only address is not reachable from outside. An empty blue box tells
    // nobody that - this hint does.
    var loaded = false;
    frame.addEventListener('load', function () { loaded = true; });
    setTimeout(function () {
      if (loaded || !wrapper.parentNode) { return; }
      var hint = document.createElement('div');
      hint.className = 'sb-fallback';
      hint.innerHTML = '<p></p><p class="sb-address"></p><p></p>';
      hint.querySelector('p').textContent = t('frameEmpty');
      hint.querySelector('.sb-address').textContent = cfg.url;
      var link = document.createElement('a');
      link.href = cfg.url;
      link.target = '_blank';
      link.rel = 'noopener';
      link.textContent = t('open');
      hint.lastElementChild.appendChild(link);
      wrapper.appendChild(hint);
    }, 6000);

    wrapper.appendChild(frame);

    document.body.appendChild(wrapper);
    document.body.classList.add('sb-active');

    /* Pass on the sign-in first, then load.

       The order matters: if the frame loads first, the login form flashes up
       and a reload would be needed afterwards. The call costs a moment once
       per page load; after that the session lasts 30 days. If it fails, the
       frame loads anyway - just with the usual login form. */
    ssoThen(function () { frame.src = cfg.url + target; });
  }

  function ssoThen(next) {
    if (!cfg || !cfg.sso || ssoTried) { next(); return; }
    ssoTried = true;
    // If the server hangs, do not wait forever - better show the login form
    // than an empty box.
    var time = setTimeout(next, 4000);
    apiFetch('/SeerrBridge/sso', { method: 'POST' })
      .then(function () { clearTimeout(time); next(); })
      .catch(function () { clearTimeout(time); next(); });
  }

  function hideView() {
    var h = document.getElementById('seerrView');
    if (h && h.parentNode) { h.parentNode.removeChild(h); }
    document.body.classList.remove('sb-active');
  }

  function checkRoute() {
    if (!cfg || !cfg.enabled) { return; }
    var active = (location.hash || '').indexOf('#/seerr') !== -1;
    if (active) { showView(); } else { hideView(); }
  }

  /* ----------------------------------------------------------------- Search */

  function searchField() {
    var candidates = document.querySelectorAll(
      'input[type="search"], input.searchfields-txtSearch, #searchTextInput,'
      + ' .searchFields input, .searchfields input, input[placeholder]');
    for (var i = 0; i < candidates.length; i++) {
      var e = candidates[i];
      if (e.offsetParent !== null && e.type !== 'password') { return e; }
    }
    return null;
  }

  function searchPage() {
    return (location.hash || '').indexOf('#/search') === 0;
  }

  function targetContainer() {
    // The visible content of the search page. Several candidates, because
    // Jellyfin mounts the search page differently depending on version.
    return document.querySelector('.searchResults')
      || document.querySelector('.mainAnimatedPage:not(.hide) .padded-left')
      || document.querySelector('.mainAnimatedPage:not(.hide)')
      || document.querySelector('#reactRoot > div:last-child');
  }

  /* Place after Jellyfin's own result groups.
     The user's own library comes first - nobody wants to hunt for what they
     already have among suggestions. Jellyfin creates each group ("Movies",
     "Shows") as its own section; inserting after the last of them is more
     reliable than appending to the container, because Jellyfin finishes its
     groups after us. */
  function classify(a) {
    var groups = document.querySelectorAll(
      '.mainAnimatedPage:not(.hide) .verticalSection, .searchResults .verticalSection');
    var last = null;
    for (var i = groups.length - 1; i >= 0; i--) {
      if (groups[i] !== a && !a.contains(groups[i])) { last = groups[i]; break; }
    }

    if (last && last.parentNode) {
      if (last.nextSibling !== a) {
        last.parentNode.insertBefore(a, last.nextSibling);
      }
      return true;
    }

    var target = targetContainer();
    if (!target) { return false; }
    if (target.lastElementChild !== a) { target.appendChild(a); }
    return true;
  }

  function section() {
    var existing = document.getElementById('seerrResult');
    if (existing) { return existing; }

    var a = document.createElement('div');
    a.id = 'seerrResult';
    // Reuse Jellyfin's own classes instead of inventing spacing: the left
    // margin is not on the section but in "padded-left" on the heading and
    // tile row. Rebuilding it means a fixed pixel value that is wrong again on
    // narrow devices - Jellyfin varies this spacing with window width.
    a.className = 'sb-section verticalSection';
    a.innerHTML =
      '<h2 class="sb-heading sectionTitle sectionTitle-cards padded-left padded-right"></h2>'
      + '<div class="sb-row padded-left padded-right"></div>';
    a.querySelector('.sb-heading').textContent = t('suggestions');
    return classify(a) ? a : null;
  }

  function stateText(z) {
    if (z === 'available') { return t('available'); }
    if (z === 'requested') { return t('requested'); }
    if (z === 'processing') { return t('processing'); }
    if (z === 'importing') { return t('importing'); }
    if (z === 'partial') { return t('partial'); }
    return '';
  }

  /* Address of a result in Seerr. Movies live under /movie/<id>, shows
     under /tv/<id> - the same TMDB id in both cases. */
  function resultTarget(e) {
    return ROUTE + '?target='
      + encodeURIComponent('/' + (e.mediaType === 'tv' ? 'tv' : 'movie') + '/' + e.tmdbId);
  }

  function statusHint(status) {
    var hint = document.createElement('span');
    hint.className = 'sb-hint';
    hint.textContent = stateText(status);
    return hint;
  }

  /* Titles on their way to the library. Their tiles follow along while the
     search page stays open: an import often takes less than a minute, so a
     status that only changes with the next search would rarely show it. */
  var IN_PROGRESS = { requested: true, processing: true, importing: true };

  function refreshStatus() {
    if (!cfg || !cfg.search || !searchPage() || document.hidden || !shownTerm) { return; }
    if (!document.querySelector('#seerrResult [data-seerr-live]')) { return; }
    var term = shownTerm;
    apiFetch('/SeerrBridge/search?all=true&q=' + encodeURIComponent(term)).then(function (d) {
      if (term !== shownTerm || !d || !d.items) { return; }
      var now = {};
      d.items.forEach(function (e) { now[e.mediaType + '/' + e.tmdbId] = e.status; });
      document.querySelectorAll('#seerrResult [data-seerr-live]').forEach(function (k) {
        var status = now[k.getAttribute('data-seerr-key')];
        if (!stateText(status) || status === k.getAttribute('data-seerr-live')) { return; }
        if (IN_PROGRESS[status]) {
          k.setAttribute('data-seerr-live', status);
        } else {
          k.removeAttribute('data-seerr-live');
        }
        var bottom = k.querySelector('.sb-bottom');
        bottom.textContent = '';
        bottom.appendChild(statusHint(status));
      });
    }).catch(function () { /* silent - the next round tries again */ });
  }

  function tile(e) {
    // A real link, not a click handler: middle-click, keyboard navigation and
    // the link target preview work like everywhere else.
    var k = document.createElement('a');
    k.className = 'sb-tile';
    k.setAttribute('href', resultTarget(e));
    k.setAttribute('title', e.overview || e.title);

    var image = document.createElement('div');
    image.className = 'sb-image';
    if (e.poster) { image.style.backgroundImage = 'url("' + e.poster + '")'; }
    k.appendChild(image);

    var title = document.createElement('div');
    title.className = 'sb-title';
    title.textContent = e.title + (e.year ? ' (' + e.year + ')' : '');
    title.title = e.overview || '';
    k.appendChild(title);

    k.setAttribute('data-seerr-key', e.mediaType + '/' + e.tmdbId);
    var bottom = document.createElement('div');
    bottom.className = 'sb-bottom';

    if (e.requestable) {
      var button = document.createElement('button');
      button.type = 'button';
      button.className = 'sb-button';
      button.textContent = t('requests');
      button.addEventListener('click', function (evt) {
        // The button sits inside a link - without this a click on
        // "Request" would also open the detail page.
        evt.preventDefault();
        evt.stopPropagation();
        button.disabled = true;
        button.textContent = t('running');
        apiFetch('/SeerrBridge/request', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ MediaType: e.mediaType, TmdbId: e.tmdbId }),
        }).then(function (r) {
          button.textContent = r && r.ok ? t('done') : (r && r.text) || t('error');
          button.classList.add(r && r.ok ? 'sb-ok' : 'sb-error');
          if (r && r.ok) { k.setAttribute('data-seerr-live', 'requested'); }
        }).catch(function () {
          button.textContent = t('error');
          button.classList.add('sb-error');
        });
      });
      bottom.appendChild(button);
    } else {
      bottom.appendChild(statusHint(e.status));
      if (IN_PROGRESS[e.status]) { k.setAttribute('data-seerr-live', e.status); }
    }

    k.appendChild(bottom);
    return k;
  }

  function search(term) {
    if (!cfg || !cfg.search || !searchPage()) { return; }
    shownTerm = term || '';
    if (!term || term.length < 2) {
      var alt = document.getElementById('seerrResult');
      if (alt && alt.parentNode) { alt.parentNode.removeChild(alt); }
      return;
    }

    apiFetch('/SeerrBridge/search?q=' + encodeURIComponent(term)).then(function (d) {
      var a = section();
      if (!a) { return; }
      // The heading is set on creation, but the section is reused. This keeps
      // the heading text in sync if it ever changes.
      var headingEl = a.querySelector('.sb-heading');
      if (headingEl && headingEl.textContent !== t('suggestions')) {
        headingEl.textContent = t('suggestions');
      }
      var row = a.querySelector('.sb-row');
      row.innerHTML = '';
      var items = (d && d.items) || [];
      if (!items.length) {
        a.parentNode.removeChild(a);
        return;
      }

      items.forEach(function (e) { row.appendChild(tile(e)); });

      classify(a);
    }).catch(function () { /* silent - search must not fail because of this */ });
  }

  function bindSearch() {
    if (!cfg || !cfg.search) { return; }
    var field = searchField();
    if (!field || field.getAttribute('data-seerr-bound')) { return; }
    field.setAttribute('data-seerr-bound', '1');
    field.addEventListener('input', function () {
      var value = field.value;
      if (searchTimer) { clearTimeout(searchTimer); }
      // Deliberately slow: searching on every keystroke loads Seerr and
      // returns results for half-typed words.
      searchTimer = setTimeout(function () { search(value); }, 450);
    });
  }

  /* ---------------------------------------------------------------- Startup */

  function refresh() {
    setHeaderButton();
    setMenuEntry();
    checkRoute();
    if (searchPage()) {
      bindSearch();
      // Jellyfin rebuilds its groups on every keystroke - afterwards our
      // section is out of place and has to be re-positioned.
      var a = document.getElementById('seerrResult');
      if (a) { classify(a); }
    }
  }

  /* The settings are only given to signed-in users, so wait for the web client's
     token first. Checking costs nothing; on the sign-in page it simply keeps waiting. */
  function signedIn() {
    try {
      return !!(window.ApiClient && window.ApiClient.accessToken && window.ApiClient.accessToken());
    } catch (e) { return false; }
  }

  function start() {
    if (!signedIn()) { setTimeout(start, 1000); return; }
    apiFetch('/SeerrBridge/config')
      .then(function (c) {
        cfg = c;
        if (!cfg || !cfg.enabled) { return; }

        var style = document.createElement('link');
        style.rel = 'stylesheet';
        style.href = baseUrl() + '/SeerrBridge/client.css';
        document.head.appendChild(style);

        window.addEventListener('hashchange', refresh);
        window.addEventListener('resize', function () {
          var h = document.getElementById('seerrView');
          if (h) { h.style.top = headerHeight() + 'px'; }
        });

        // React rebuilds the header on every page change and throws out
        // anything foreign. The observer re-adds it afterwards - throttled,
        // because otherwise it fires on every little change in the tree.
        var scheduled = false;
        observer = new MutationObserver(function () {
          if (scheduled) { return; }
          scheduled = true;
          setTimeout(function () { scheduled = false; refresh(); }, 120);
        });
        observer.observe(document.body, { childList: true, subtree: true });

        /* Additionally, a quiet periodic re-check.
           The observer alone is not enough: while React rebuilds a page, it
           fires mid-rebuild. If the button disappears then or the template is
           missing at that moment, re-adding it does nothing - and afterwards
           no further change triggers it again. The button would stay gone until
           the next click. A periodic check costs one DOM query and makes this
           independent of timing. Short enough that the gap after a page change
           does not show as flicker. */
        setInterval(refresh, 400);
        setInterval(refreshStatus, 15000);

        refresh();
      })
      .catch(function () {
        /* Not configured, or the token was no longer valid: try again after the next sign-in. */
        setTimeout(start, 30000);
      });
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', start);
  } else {
    start();
  }
})();
