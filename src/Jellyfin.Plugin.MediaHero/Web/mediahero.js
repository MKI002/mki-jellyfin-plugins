/*
 * Media Hero - home screen banner for Jellyfin 12
 *
 * Two parts:
 *   MediaHero.render(...)  draws a banner into any element. The configuration
 *                          page calls exactly this function for its preview -
 *                          so the preview cannot show anything other than
 *                          the real thing.
 *   The observer below     mounts the banner on the home screen.
 *
 * On speed: the server delivers the finished list in a single response. No
 * items are fetched one by one here, and exactly one image per visible slide
 * is held in memory - the next one is preloaded, the others are not. No timer
 * runs while the banner is not visible.
 */
(function () {
  'use strict';

  var ROOT = 'mediahero-root';
  var state = null;

  /* UI labels. English only. */
  var TEXTS = {
    play: 'Play', details: 'Details', trailer: 'Trailer', favorite: 'Favorite',
    empty: 'Nothing to show – filters too strict?',
    entry: 'Item', hour: 'h', minute: 'min',
  };

  function t(key) {
    return TEXTS[key] || key;
  }

  // ----------------------------------------------------------------- Helpers
  function el(tag, className, text) {
    var n = document.createElement(tag);
    if (className) n.className = className;
    if (text != null) n.textContent = text;
    return n;
  }

  function baseUrl() {
    try {
      if (window.ApiClient && ApiClient.serverAddress) return ApiClient.serverAddress();
    } catch (e) { /* ignore */ }
    return '';
  }

  function imageUrl(item, kind, width) {
    var tag = kind === 'Logo' ? item.LogoTag
      : kind === 'Primary' ? item.PosterTag
        : kind === 'Thumb' ? item.ThumbTag : item.BackdropTag;
    if (!tag) return null;
    var u = baseUrl() + '/Items/' + item.Id + '/Images/' + kind + '/0'
      + '?fillWidth=' + width + '&quality=' + (kind === 'Logo' ? 90 : 80)
      + '&v=' + encodeURIComponent(tag);
    return u;
  }

  function minutes(m) {
    if (!m) return null;
    var h = Math.floor(m / 60), r = m % 60;
    return h > 0 ? h + ' ' + t('hour') + ' ' + r + ' ' + t('minute')
                 : r + ' ' + t('minute');
  }

  function reduced() {
    try {
      return window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    } catch (e) { return false; }
  }

  // ----------------------------------------------------------------- Drawing
  function render(target, items, d, options) {
    options = options || {};
    if (!target) return null;
    target.innerHTML = '';
    if (!items || !items.length) {
      target.appendChild(el('div', 'mh-empty', t('empty')));
      return null;
    }

    /* Shuffle per call - on a copy, so the list fetched from the server stays
       unchanged and a second call does not start from an already shuffled
       order. Deliberately not in the preview: there, only what you are
       currently adjusting should change. */
    if (d.shuffleOnLoad && options.preview !== true) {
      items = items.slice();
      for (var mi = items.length - 1; mi > 0; mi--) {
        var mj = Math.floor(Math.random() * (mi + 1));
        var mt = items[mi]; items[mi] = items[mj]; items[mj] = mt;
      }
    }

    var isStatic = options.isStatic === true
      || d.transition === 'None'
      || (d.respectReducedMotion && reduced());

    var wrap = el('div', 'mh-wrap mh-layout-' + (d.layout || 'Fullwidth').toLowerCase());
    wrap.style.setProperty('--mh-h', (d.heightVh || 56) + 'vh');
    wrap.style.setProperty('--mh-maxh', (d.maxHeightPx || 720) + 'px');
    wrap.style.setProperty('--mh-radius', (d.cornerRadius || 0) + 'px');
    wrap.style.setProperty('--mh-scrim', ((d.scrimStrength == null ? 70 : d.scrimStrength) / 100));

    // Fine-grained sizes as CSS variables - keeps the stylesheet static while
    // everything stays adjustable.
    function setSize(name, value, standard, unit) {
      wrap.style.setProperty(name, (value == null ? standard : value) + (unit || ''));
    }
    setSize('--mh-logo-w', d.logoMaxWidthPercent, 34, '%');
    setSize('--mh-logo-h', d.logoMaxHeightPercent, 40, '%');
    setSize('--mh-text-l', d.textLeftPercent, 4, '%');
    setSize('--mh-text-b', d.textBottomPercent, 8, '%');
    setSize('--mh-text-w', d.textWidthPercent, 52, '%');
    setSize('--mh-gap', (d.elementGap == null ? 7 : d.elementGap) / 10, 0.7, 'em');
    setSize('--mh-title-s', (d.titleScale == null ? 100 : d.titleScale) / 100, 1, '');
    setSize('--mh-text-s', (d.textScale == null ? 100 : d.textScale) / 100, 1, '');
    setSize('--mh-button-s', (d.buttonScale == null ? 100 : d.buttonScale) / 100, 1, '');
    setSize('--mh-fade', d.bottomFadePercent, 18, '%');
    wrap.setAttribute('data-fade', String(d.bottomFadePercent == null ? 18 : d.bottomFadePercent));

    var stage = el('div', 'mh-scene');
    wrap.appendChild(stage);

    var slides = items.map(function (item, i) {
      var f = el('div', 'mh-slide mh-transition-' + (d.transition || 'Fade').toLowerCase());
      f.setAttribute('aria-hidden', i === 0 ? 'false' : 'true');

      var image = el('div', 'mh-image');
      f.appendChild(image);
      f.appendChild(el('div', 'mh-scrim'));

      var text = el('div', 'mh-text');

      var logo = imageUrl(item, 'Logo', 520);
      if (d.showLogo && logo) {
        var img = el('img', 'mh-logo');
        img.alt = item.Name;
        // The first slide's logo is visible immediately - lazy loading would
        // mean it pops in afterwards.
        img.loading = i === 0 ? 'eager' : 'lazy';
        img.decoding = 'async';
        if (i === 0 && 'fetchPriority' in img) { img.fetchPriority = 'high'; }
        img.src = logo;
        text.appendChild(img);
      } else if (d.showTitleWhenNoLogo !== false) {
        text.appendChild(el('h2', 'mh-title', item.Name));
      }

      var meta = el('div', 'mh-meta');
      if (d.showYear && item.Year) meta.appendChild(el('span', 'mh-chip', String(item.Year)));
      if (d.showRating && item.Rating) {
        meta.appendChild(el('span', 'mh-chip mh-star', '★ ' + item.Rating.toFixed(1)));
      }
      if (d.showOfficialRating && item.OfficialRating) {
        meta.appendChild(el('span', 'mh-chip mh-rating', item.OfficialRating));
      }
      if (d.showRuntime && item.RuntimeMinutes) {
        meta.appendChild(el('span', 'mh-chip', minutes(item.RuntimeMinutes)));
      }
      if (d.showGenres && item.Genres && item.Genres.length) {
        meta.appendChild(el('span', 'mh-chip', item.Genres.slice(0, 3).join(' · ')));
      }
      if (meta.childNodes.length) text.appendChild(meta);

      if (d.showOverview && item.Overview) {
        var p = el('p', 'mh-content', item.Overview);
        p.style.setProperty('--mh-lines', d.overviewLines || 3);
        text.appendChild(p);
      }

      var buttons = el('div', 'mh-buttons');
      if (d.showPlayButton) {
        buttons.appendChild(button('▶  ' + t('play'), 'mh-primary', function () {
          navigate('#/details?id=' + item.Id + '&play=1', options);
        }, options));
      }
      if (d.showDetailsButton) {
        buttons.appendChild(button(t('details'), '', function () {
          navigate('#/details?id=' + item.Id, options);
        }, options));
      }
      if (d.showTrailerButton) {
        buttons.appendChild(button(t('trailer'), '', function () {
          navigate('#/details?id=' + item.Id, options);
        }, options));
      }
      if (d.showFavoriteButton) {
        buttons.appendChild(button('♡', 'mh-round', function () { }, options));
      }
      if (buttons.childNodes.length) text.appendChild(buttons);

      f.appendChild(text);
      stage.appendChild(f);
      return { el: f, image: image, item: item, loaded: false };
    });

    // Position indicator
    var indicator = null;
    var kind = d.indicator || 'Dots';
    if (kind !== 'None' && items.length > 1) {
      indicator = el('div', 'mh-indicator mh-indicator-' + kind.toLowerCase());
      for (var i = 0; i < items.length; i++) {
        (function (n) {
          var dot = el('button', 'mh-dot');
          dot.type = 'button';
          dot.setAttribute('aria-label', t('entry') + ' ' + (n + 1));
          if (kind === 'Numbers') dot.textContent = String(n + 1);
          if (kind === 'Thumbnails') {
            // Do NOT name this t: it would shadow the label function t() in
            // the whole enclosing scope (var hoisting).
            var preview = imageUrl(items[n], 'Thumb', 200)
              || imageUrl(items[n], 'Backdrop', 200);
            if (preview) dot.style.backgroundImage = 'url("' + preview + '")';
          }
          dot.addEventListener('click', function () { show(n, true); });
          indicator.appendChild(dot);
        })(i);
      }
      wrap.appendChild(indicator);
    }

    target.appendChild(wrap);

    // ------------------------------------------------------------- Playback
    var current = -1;
    var timer = null;
    var paused = false;

    function load(n) {
      var f = slides[n];
      if (!f || f.loaded) return;
      var u = imageUrl(f.item, 'Backdrop', 1920) || imageUrl(f.item, 'Thumb', 1920);
      if (u) f.image.style.backgroundImage = 'url("' + u + '")';
      f.loaded = true;
    }

    function show(n, manual) {
      if (n === current) return;
      n = (n + slides.length) % slides.length;
      slides.forEach(function (f, i) {
        f.el.classList.toggle('mh-active', i === n);
        f.el.setAttribute('aria-hidden', i === n ? 'false' : 'true');
      });
      if (indicator) {
        // Distance to the current slide as an attribute - the CSS turns it into
        // a small window of dots that moves along. Distant dots get width 0
        // and drop out of the flow instead of covering the banner with thirty
        // dots.
        Array.prototype.forEach.call(indicator.children, function (k, i) {
          k.classList.toggle('mh-active', i === n);
          k.setAttribute('data-fern', String(Math.min(Math.abs(i - n), 4)));
        });
      }
      current = n;
      load(n);
      load((n + 1) % slides.length); // preload only the next slide
      if (manual) restart();
    }

    function next() { show(current + 1); }

    function restart() {
      if (timer) { clearInterval(timer); timer = null; }
      if (isStatic || !d.autoplay || slides.length < 2 || options.passive) return;
      timer = setInterval(function () { if (!paused) next(); },
        Math.max(2, d.intervalSeconds || 9) * 1000);
    }

    if (d.pauseOnHover !== false) {
      wrap.addEventListener('mouseenter', function () { paused = true; });
      wrap.addEventListener('mouseleave', function () { paused = false; });
    }

    if (d.enableSwipe !== false) {
      var x0 = null;
      wrap.addEventListener('touchstart', function (e) { x0 = e.touches[0].clientX; }, { passive: true });
      wrap.addEventListener('touchend', function (e) {
        if (x0 == null) return;
        var dx = e.changedTouches[0].clientX - x0;
        if (Math.abs(dx) > 45) show(current + (dx < 0 ? 1 : -1), true);
        x0 = null;
      }, { passive: true });
    }

    var keys = null;
    if (d.enableKeyboard !== false && !options.passive) {
      keys = function (e) {
        if (!document.body.contains(wrap)) return;
        if (e.key === 'ArrowRight') show(current + 1, true);
        if (e.key === 'ArrowLeft') show(current - 1, true);
      };
      document.addEventListener('keydown', keys);
    }

    // Pause the timer while the banner is not visible - saves work in
    // background tabs and when scrolled down.
    var observer = null;
    if (window.IntersectionObserver && !options.passive) {
      observer = new IntersectionObserver(function (e) {
        paused = !e[0].isIntersecting;
      }, { threshold: 0.15 });
      observer.observe(wrap);
    }

    show(0);
    restart();

    return {
      destroy: function () {
        if (timer) clearInterval(timer);
        if (keys) document.removeEventListener('keydown', keys);
        if (observer) observer.disconnect();
        target.innerHTML = '';
      },
      show: show,
    };
  }

  function button(text, className, action, options) {
    var b = el('button', 'mh-button ' + (className || ''), text);
    b.type = 'button';
    if (!options.passive) b.addEventListener('click', action);
    return b;
  }

  function navigate(hash, options) {
    if (options && options.passive) return;
    window.location.hash = hash;
  }

  // ----------------------------------------------------------------- Mounting
  function isHomePage() {
    var h = window.location.hash || '';
    return h.indexOf('home') !== -1 || h === '' || h === '#/' || h === '#!/';
  }

  /*
   * The anchor the banner is inserted BEFORE.
   *
   * Important: not inside it. The web client builds the sections with
   *     e.innerHTML = h;  e.classList.add("homeSectionsContainer");
   * which immediately throws out any inserted child. As a sibling in front
   * of it, the banner survives every rebuild.
   */
  function findAnchor() {
    var k = document.querySelector('.homeSectionsContainer')
      || document.querySelector('.homePage .sections')
      || document.querySelector('[data-type="home"] .sections');
    return k && k.parentNode ? k : null;
  }

  var data = null;
  // Whose list `data` is. After signing out and in as someone else in the same tab it must not be shown again.
  var dataOwner = '';
  var running = false;
  var pendingFetch = null;

  /* The browser-side cache.

     The reason: the fetch used to start only once Jellyfin's home screen was
     done - after about half a second - and then network, build and image came
     on top. The banner visibly popped in late.

     With a stored copy it is there instantly on the second visit, without
     waiting for a single request. The fresh list is fetched alongside and
     only redrawn if it really differs - otherwise it flickers on every visit.

     The key includes the user id: on a shared device nobody should briefly
     see the previous user's list. */
  var STORAGE_DAYS = 7;

  /* The user id - even when ApiClient is not ready yet.

     This is exactly where the cache failed at first: on the early read
     ApiClient was not there yet, so the id was empty; on the later write it
     was set. Two different keys, never a hit. But the web client stores its
     credentials in local storage itself, and that is available from the very
     first moment. */
  function currentUserId() {
    try {
      if (window.ApiClient && ApiClient.getCurrentUserId) {
        var u = ApiClient.getCurrentUserId();
        if (u) return u;
      }
    } catch (e) { /* ignore */ }
    try {
      var raw = localStorage.getItem('jellyfin_credentials');
      if (raw) {
        var o = JSON.parse(raw);
        var srv = o && o.Servers && o.Servers[0];
        if (srv && srv.UserId) return srv.UserId;
      }
    } catch (e) { /* ignore */ }
    return '';
  }

  // Class and variable names used before 1.5.1.0, so custom CSS written for them keeps working.
  var LEGACY_CSS_NAMES = {
    'mh-aktiv': 'mh-active', 'mh-anzeige': 'mh-indicator', 'mh-anzeige-dots': 'mh-indicator-dots',
    'mh-anzeige-numbers': 'mh-indicator-numbers', 'mh-anzeige-progressbar': 'mh-indicator-progressbar',
    'mh-anzeige-thumbnails': 'mh-indicator-thumbnails', 'mh-bild': 'mh-image', 'mh-buehne': 'mh-scene',
    'mh-eigenes-css': 'mh-custom-css', 'mh-folie': 'mh-slide', 'mh-fsk': 'mh-rating', 'mh-inhalt': 'mh-content',
    'mh-knoepfe': 'mh-buttons', 'mh-knopf': 'mh-button', 'mh-knopf-s': 'mh-button-s', 'mh-kopf': 'mh-header',
    'mh-kopf-el': 'mh-header-el', 'mh-kopf-frei': 'mh-header-clear', 'mh-leer': 'mh-empty',
    'mh-primaer': 'mh-primary', 'mh-punkt': 'mh-dot', 'mh-rund': 'mh-round', 'mh-stern': 'mh-star',
    'mh-titel': 'mh-title', 'mh-titel-s': 'mh-title-s', 'mh-uebergang': 'mh-transition',
    'mh-uebergang-fade': 'mh-transition-fade', 'mh-uebergang-kenburns': 'mh-transition-kenburns',
    'mh-uebergang-none': 'mh-transition-none', 'mh-uebergang-slide': 'mh-transition-slide',
    'mh-verschmolzen': 'mh-merged', 'mh-vorladen': 'mh-preload', 'mh-zeilen': 'mh-lines'
  };

  function upgradeCss(css) {
    // Only whole names: not inside longer words or paths (e.g. url(/img/mh-bild.png)).
    return String(css)
      .replace(/(^|[^A-Za-z0-9_\/-]|--)(mh-[a-z0-9-]+)(?![A-Za-z0-9_-])/g, function (all, before, cls) {
        return before + (Object.prototype.hasOwnProperty.call(LEGACY_CSS_NAMES, cls) ? LEGACY_CSS_NAMES[cls] : cls);
      })
      .replace(/\[data-nutzer(?![A-Za-z0-9_-])/g, '[data-user');
  }

  var STORAGE_PREFIX = 'mediahero.list.v2.';
  // Cache keys written by versions before 1.5.1.0 (removed on the next save).
  var LEGACY_STORAGE_PREFIX = 'mediahero.liste.v1.';

  function storageKey(forUser) {
    return STORAGE_PREFIX + (forUser == null ? currentUserId() : forUser);
  }

  // Removes cache entries written by versions before 1.5.1.0, whoever they belong to.
  function dropLegacyStorage() {
    try {
      for (var i = localStorage.length - 1; i >= 0; i--) {
        var k = localStorage.key(i);
        if (k && k.indexOf(LEGACY_STORAGE_PREFIX) === 0) localStorage.removeItem(k);
      }
    } catch (e) { /* storage blocked */ }
  }

  function fromStorage() {
    try {
      var raw = localStorage.getItem(storageKey());
      if (!raw) return null;
      var o = JSON.parse(raw);
      if (!o || !o.savedAt || !o.data) return null;
      if (Date.now() - o.savedAt > STORAGE_DAYS * 86400000) return null;
      return o.data;
    } catch (e) { return null; }
  }

  function inStorage(j, forUser) {
    try {
      if (!forUser) return;
      // Only the current user's list stays on the device: on a shared one nobody can read another user's titles.
      for (var i = localStorage.length - 1; i >= 0; i--) {
        var k = localStorage.key(i);
        if (k && ((k.indexOf(STORAGE_PREFIX) === 0 && k !== storageKey(forUser)) || k.indexOf(LEGACY_STORAGE_PREFIX) === 0)) localStorage.removeItem(k);
      }
      localStorage.setItem(storageKey(forUser),
        JSON.stringify({ savedAt: Date.now(), data: j }));
    } catch (e) { /* full or blocked - then do without */ }
  }

  /* Does the web client already have a token?

     Important, because requests sent too early otherwise go out
     unauthenticated and come back with 401 - measured at 190 ms, long before
     ApiClient was ready. That fetch was wasted and had to be repeated later.
     Better to wait a few milliseconds than to throw a request away. */
  function hasToken() {
    try {
      return !!(window.ApiClient && ApiClient.accessToken && ApiClient.accessToken());
    } catch (e) { return false; }
  }

  function onceReady() {
    return new Promise(function (done) {
      if (hasToken()) { done(); return; }
      var n = 0;
      var poll = setInterval(function () {
        // Give up after about three seconds and try anyway - without a
        // login there is nothing to show anyway.
        if (hasToken() || ++n > 100) { clearInterval(poll); done(); }
      }, 30);
    });
  }

  function fromServer() {
    if (pendingFetch) return pendingFetch;
    var owner = '';
    pendingFetch = onceReady().then(function () {
      owner = currentUserId();
      var header = {};
      try {
        if (window.ApiClient && ApiClient.accessToken()) {
          header['Authorization'] = 'MediaBrowser Token="' + ApiClient.accessToken() + '"';
        }
      } catch (e) { /* ignore */ }
      return fetch(baseUrl() + '/MediaHero/items', { headers: header, credentials: 'same-origin' });
    })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (j) {
        pendingFetch = null;
        // Someone else signed in while the request was under way: this list is not theirs.
        if (!owner || owner !== currentUserId()) return null;
        if (j && j.Items && j.Items.length) { inStorage(j, owner); preload(j); }
        // Nothing left for this user: the stored titles must not flash up again on the next visit.
        else if (j) { try { localStorage.removeItem(storageKey(owner)); } catch (e) { /* ignore */ } }
        return j;
      })
      .catch(function () { pendingFetch = null; return null; });
    return pendingFetch;
  }

  /* Announce the first image as soon as the list is known.

     The browser then loads it in parallel with everything else instead of
     only once the slide is in the DOM. The URL must match the one used when
     drawing character for character - otherwise it is loaded twice. */
  function preload(j) {
    try {
      if (!j || !j.Items || !j.Items.length) return;
      if (document.getElementById('mh-preload')) return;
      var u = imageUrl(j.Items[0], 'Backdrop', 1920) || imageUrl(j.Items[0], 'Thumb', 1920);
      if (!u) return;
      var l = document.createElement('link');
      l.id = 'mh-preload';
      l.rel = 'preload';
      l.as = 'image';
      l.href = u;
      if ('fetchPriority' in l) { l.fetchPriority = 'high'; }
      document.head.appendChild(l);
    } catch (e) { /* ignore */ }
  }

  function redraw() {
    var available = document.getElementById(ROOT);
    if (available && available.parentNode) { available.parentNode.removeChild(available); }
    if (state) { state.destroy(); state = null; }
    mount();
  }

  function loadItems() {
    var forUser = currentUserId();
    if (data && dataOwner === forUser) return Promise.resolve(data);
    data = null;
    dataOwner = forUser;

    var alt = fromStorage();
    if (alt && alt.Items && alt.Items.length) {
      data = alt;
      preload(alt);
      // Refresh alongside. Redraw only on a real change.
      fromServer().then(function (j) {
        if (!j || !j.Items || dataOwner !== forUser) return;
        if (j.BuiltAtUnix && alt.BuiltAtUnix && j.BuiltAtUnix === alt.BuiltAtUnix) return;
        data = j;
        redraw();
      });
      return Promise.resolve(alt);
    }

    return fromServer().then(function (j) {
      if (dataOwner !== forUser) return null;
      data = j;
      return j;
    });
  }

  function mount() {
    if (running) return;
    if (!isHomePage()) {
      if (state) { state.destroy(); state = null; }
      observeHeader(false);
      return;
    }
    var anchor = findAnchor();
    if (!anchor) return;
    var available = document.getElementById(ROOT);
    if (available && available.getAttribute('data-user') !== currentUserId()) {
      // A banner drawn for the previous user of this tab.
      if (available.parentNode) available.parentNode.removeChild(available);
      if (state) { state.destroy(); state = null; }
      available = null;
    }
    if (available) return;

    running = true;
    loadItems().then(function (j) {
      running = false;
      if (!j || !j.Display || j.Display.enabled === false) return;
      if (!isHomePage()) return;
      var anchor2 = findAnchor();
      if (!anchor2 || document.getElementById(ROOT)) return;

      var host = el('div', 'mh-host');
      host.id = ROOT;
      host.setAttribute('data-user', dataOwner);
      // as a sibling BEFORE it, not as a child - otherwise the next
      // innerHTML rebuild of the sections removes the banner
      anchor2.parentNode.insertBefore(host, anchor2);

      if (j.Display.customCss) {
        var s = document.getElementById('mh-custom-css') || el('style');
        s.id = 'mh-custom-css';
        s.textContent = upgradeCss(j.Display.customCss);
        document.head.appendChild(s);
      }

      if (j.Display.blendIntoHeader !== false) {
        host.classList.add('mh-merged');
        observeHeader(true);
      } else {
        observeHeader(false);
      }

      state = render(host, j.Items, j.Display, {});
    });
  }

  /*
   * Pull the banner up under the header bar.
   *
   * The height is measured rather than guessed - it differs by window width
   * and Jellyfin version. The header is only transparent while the page is at
   * the very top; as soon as it scrolls, it gets its background back,
   * otherwise the navigation disappears into the image.
   */
  /*
   * Find the header bar without knowing its class name.
   *
   * Jellyfin 12 mixes the old UI with Material UI; depending on the view the
   * element is .skinHeader or .MuiAppBar-root. Instead of guessing, take
   * whatever measurably sticks to the top: wide, anchored at the top, fixed
   * position and of plausible height. That also survives future rewrites.
   */
  function headerElement() {
    var candidates = document.querySelectorAll(
      '.skinHeader, header, .MuiAppBar-root, [class*="appBar"], [class*="skinHeader"]');
    var best = null;
    for (var i = 0; i < candidates.length; i++) {
      var e = candidates[i];
      var r = e.getBoundingClientRect();
      var s = getComputedStyle(e);
      if (r.width < 400 || r.height < 24 || r.height > 200 || r.top > 4) continue;
      if (['fixed', 'absolute', 'sticky'].indexOf(s.position) === -1) continue;
      if (!best || r.height > best.h) best = { e: e, h: r.height };
    }
    return best ? best.e : null;
  }

  var markedHeader = null;

  function measureHeader() {
    var header = headerElement();
    if (markedHeader && markedHeader !== header) markedHeader.classList.remove('mh-header-el');
    markedHeader = header;
    var h = header ? Math.round(header.getBoundingClientRect().height) : 0;
    if (header) header.classList.add('mh-header-el');
    document.documentElement.style.setProperty('--mh-header', h + 'px');
    return h;
  }

  var headerActive = false;

  function observeHeader(an) {
    headerActive = an;
    if (!an) {
      document.body.classList.remove('mh-header-clear');
      if (markedHeader) { markedHeader.classList.remove('mh-header-el'); markedHeader = null; }
      return;
    }
    // The UI sometimes builds the header later than the banner; so measure
    // a few times instead of guessing once.
    [0, 150, 400, 900, 1800].forEach(function (t) {
      setTimeout(function () { if (headerActive) { measureHeader(); checkScroll(); } }, t);
    });
  }

  function scrollValue() {
    var k = document.querySelector('.mainAnimatedPage.skinBody')
      || document.querySelector('.skinBody')
      || document.scrollingElement;
    return Math.max(
      window.pageYOffset || 0,
      k && k.scrollTop ? k.scrollTop : 0);
  }

  function checkScroll() {
    if (!headerActive) return;
    var atTop = scrollValue() < 30;
    var host = document.getElementById(ROOT);
    document.body.classList.toggle('mh-header-clear', atTop && !!host);
  }

  function style() {
    if (document.getElementById('mh-css')) return;
    var l = document.createElement('link');
    l.id = 'mh-css';
    l.rel = 'stylesheet';
    l.href = baseUrl() + '/MediaHero/client.css';
    document.head.appendChild(l);
  }

  window.MediaHero = { render: render, imageUrl: imageUrl };

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', start);
  } else {
    start();
  }

  function start() {
    dropLegacyStorage();
    style();
    /* Kick off immediately.

       This is the biggest single win: the fetch used to start only after
       Jellyfin's home screen had finished rendering, because mount()
       bailed out earlier on the missing anchor. So Jellyfin's build and ours
       ran one after the other instead of in parallel. Now it is started
       here - by the time the home screen is up, the list is usually ready. */
    loadItems();
    mount();
    window.addEventListener('hashchange', function () {
      /* This used to discard everything and refetch on the next build - which
         cost a request on every back-and-forth, during which the banner was
         missing. Now the existing one stays and is checked alongside. */
      fromServer().then(function (j) {
        if (!j || !j.Items) return;
        if (data && dataOwner === currentUserId() && j.BuiltAtUnix && data.BuiltAtUnix === j.BuiltAtUnix) return;
        data = j;
        dataOwner = currentUserId();
        redraw();
      });
      setTimeout(mount, 60);
    });
    // The web client rebuilds the home screen without changing the URL.
    // The observer fires on every DOM change. Without throttling that would be
    // hundreds of calls per page build - throttled it costs practically nothing.
    var throttle = null;
    ['scroll', 'wheel', 'touchmove'].forEach(function (e) {
      document.addEventListener(e, checkScroll, { passive: true, capture: true });
    });
    window.addEventListener('resize', function () { if (headerActive) measureHeader(); });

    var mo = new MutationObserver(function () {
      if (throttle) return;
      throttle = setTimeout(function () { throttle = null; mount(); }, 120);
    });
    mo.observe(document.body, { childList: true, subtree: true });
  }
})();
