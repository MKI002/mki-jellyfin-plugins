/* MKI App Hint: a small card in the web player that tells someone their video is being transcoded, but only when the
   app for their device would play it as it is. The server decides (it knows the file and why it is transcoded); this
   script says what kind of device it is, asks the browser about its decoder when the server wants to know, and draws
   the card. Only loaded while an administrator has the hint turned on, and never runs inside an app. */
(function () {
    'use strict';
    if (window.MkiAppHint) {
        return;
    }

    var T = {
        appCan: 'Your browser can\u2019t play this in original quality. The {app} app can.',
        get: 'Get the app',
        never: 'Don\u2019t show again',
        close: 'Close',
        then: 'Then sign in to this server:',
        copy: 'Copy',
        copied: 'Copied'
    };
    /* seconds after the start at which the server is asked: Jellyfin needs a moment to know about a transcode */
    var ASK_AT = [6, 11, 18, 30], STAYS = 20000;

    /* ---------- the card. Also used by the settings page for its preview. ---------- */
    var css = [
        '.mkiah{position:fixed;top:calc(4.6em + env(safe-area-inset-top,0px));right:calc(1.2em + env(safe-area-inset-right,0px));z-index:1100;box-sizing:border-box;',
        'width:25em;max-width:calc(100vw - 2.4em);padding:1em 1.1em;border-radius:.8em;background:rgba(24,24,26,.94);color:#fff;text-align:left;',
        'box-shadow:0 8px 32px rgba(0,0,0,.5),inset 0 0 0 1px rgba(255,255,255,.1);font-size:.95rem;line-height:1.4;',
        'opacity:0;transform:translateY(-.6em);transition:opacity .25s,transform .25s}',
        '.mkiah.is-on{opacity:1;transform:none}',
        '.mkiah__row{display:flex;gap:.8em;align-items:flex-start}',
        '.mkiah__pic{flex:none;display:grid;place-items:center;width:2.5em;height:2.5em;border-radius:.6em;background:rgba(0,164,220,.18);color:#4cc4ee}.mkiah__pic svg{width:1.5em;height:1.5em}',
        '.mkiah__text{flex:1 1 auto;min-width:0;margin:0;overflow-wrap:anywhere}',
        '.mkiah__x{flex:none;width:44px;height:44px;margin:-.75em -.8em -.5em -.4em;padding:0;border:0;border-radius:50%;background:none;color:rgba(255,255,255,.75);font:inherit;font-size:1.5em;line-height:1;cursor:pointer}',
        '.mkiah__x:hover{color:#fff}',
        '.mkiah__acts{display:flex;flex-wrap:wrap;gap:.4em .6em;align-items:center;margin-top:.8em}',
        '.mkiah__get,.mkiah__quiet{box-sizing:border-box;min-height:40px;display:inline-flex;align-items:center;margin:0;padding:.4em 1.1em;border:0;border-radius:.45em;font:inherit;font-weight:600;text-decoration:none;cursor:pointer}',
        '.mkiah__get{background:#0079a5;color:#fff}.mkiah__get:hover{background:#0089bb}',
        '.mkiah__quiet{padding:.4em .7em;background:none;color:rgba(255,255,255,.78);font-weight:400}.mkiah__quiet:hover{color:#fff;background:rgba(255,255,255,.08)}',
        '.mkiah a:focus-visible,.mkiah button:focus-visible{outline:2px solid #fff;outline-offset:2px}',
        '.mkiah__addr{display:flex;gap:.5em;align-items:center;margin-top:.5em;padding:.2em .2em .2em .8em;border-radius:.45em;background:rgba(255,255,255,.1)}',
        '.mkiah__addr code{flex:1 1 auto;min-width:0;font-family:inherit;font-weight:600;overflow-wrap:anywhere;-webkit-user-select:all;user-select:all}',
        '@media (max-width:40em){.mkiah{left:1.2em;right:1.2em;width:auto;max-width:none}}',
        '@media (prefers-reduced-motion:reduce){.mkiah{transition:none}}'
    ].join('');

    function node(tag, cls, text) { var n = document.createElement(tag); if (cls) n.className = cls; if (text != null) n.textContent = text; return n; }
    function button(cls, text, onClick) { var b = node('button', cls, text); b.type = 'button'; b.mkiAct = onClick; b.addEventListener('click', onClick); return b; }

    /* a phone or a computer screen with a download arrow: get the app for this device */
    function picture(mobile) {
        var box = node('span', 'mkiah__pic'), ns = 'http://www.w3.org/2000/svg', svg = document.createElementNS(ns, 'svg'), path = document.createElementNS(ns, 'path');
        svg.setAttribute('viewBox', '0 0 24 24'); svg.setAttribute('fill', 'none'); svg.setAttribute('stroke', 'currentColor'); svg.setAttribute('stroke-width', '2');
        svg.setAttribute('stroke-linecap', 'round'); svg.setAttribute('stroke-linejoin', 'round');
        path.setAttribute('d', mobile ? 'M8 2h8a2 2 0 0 1 2 2v16a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2zM12 7v7M9.3 11.5 12 14.2l2.7-2.7M11 18.5h2'
            : 'M4 3h16a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2zM12 6.3v6.5M9.2 10.2 12 13l2.8-2.8M8 21h8M12 17v4');
        svg.appendChild(path); box.appendChild(svg);
        return box;
    }

    /* o: { mobile, appName, link, note, message, server, onGet, onNever, onClose } */
    function card(o) {
        if (!document.getElementById('mkiahCss')) {
            var style = node('style', null, css); style.id = 'mkiahCss';
            document.head.appendChild(style);
        }
        var c = node('div', 'mkiah'), row = node('div', 'mkiah__row'), pic = picture(o.mobile);
        c.setAttribute('role', 'region'); c.setAttribute('aria-label', T.get);
        pic.setAttribute('aria-hidden', 'true');
        var text = node('p', 'mkiah__text', (o.message || T.appCan).split('{app}').join(o.appName));
        text.setAttribute('role', 'status');
        var x = button('mkiah__x', '\u00d7', function () { o.onClose(); });
        x.setAttribute('aria-label', T.close); x.title = T.close;
        row.appendChild(pic); row.appendChild(text); row.appendChild(x);
        c.appendChild(row);
        var acts = node('div', 'mkiah__acts'), get = node('a', 'mkiah__get', T.get);
        get.href = o.link; get.target = '_blank'; get.rel = 'noopener noreferrer';
        get.addEventListener('click', got);
        function got() {
            /* the store opens in a new tab; here the card turns into what is needed next: the server's address */
            setTimeout(function () { if (acts.parentNode) next(c, text, acts, o); }, 0);
            o.onGet();
        }
        acts.appendChild(get);
        acts.appendChild(button('mkiah__quiet', T.never, function () { o.onNever(); }));
        c.appendChild(acts);
        /* The player's own shortcuts (space, arrows, click to pause) must not react to the card. It also swallows the click
           a key press makes on anything it did not see the key for, so Enter and Space are handled here. */
        ['keydown', 'click', 'dblclick', 'wheel'].forEach(function (e) { c.addEventListener(e, function (ev) { ev.stopPropagation(); }); });
        c.addEventListener('keydown', function (ev) {
            var on = ev.target.closest('a,button');
            if (!on || ev.repeat || ev.ctrlKey || ev.altKey || ev.metaKey || (ev.key !== 'Enter' && ev.key !== ' ')) return;
            ev.preventDefault();
            if (on === get) { window.open(o.link, '_blank', 'noopener,noreferrer'); got(); } else if (on.mkiAct) on.mkiAct();
        });
        return c;
    }

    function next(c, text, acts, o) {
        text.textContent = (o.note ? o.note + ' ' : '') + T.then;
        var addr = node('div', 'mkiah__addr'), code = node('code', null, o.server);
        addr.appendChild(code);
        if (navigator.clipboard && navigator.clipboard.writeText) {
            var copy = button('mkiah__quiet', T.copy, function () {
                navigator.clipboard.writeText(o.server).then(function () { copy.textContent = T.copied; }, function () { copy.remove(); });
            });
            addr.appendChild(copy);
        }
        c.replaceChild(addr, acts);
        var focus = addr.querySelector('button') || c.querySelector('.mkiah__x');
        if (focus) focus.focus();
    }

    window.MkiAppHint = { card: card };

    /* ---------- what kind of device is this? Null where no app is known to help ---------- */
    function platform() {
        var ua = navigator.userAgent || '';
        /* TVs, sticks and consoles: a browser there says nothing reliable about what an app could play */
        if (/Web0S|webOS|Tizen|SMART-TV|SmartTV|HbbTV|NetCast|VIDAA|AFT[A-Z0-9]|CrKey|BRAVIA|Android TV|GoogleTV|Xbox|PlayStation|Nintendo|CrOS/i.test(ua)) return null;
        /* a page inside another app */
        if (/; wv\)/.test(ua)) return null;
        /* iPads introduce themselves as Macs, but no Mac has a touch screen */
        if (/iPhone|iPad|iPod/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return 'ios';
        if (/Android/.test(ua)) return 'android';
        if (/Windows NT/.test(ua)) return 'windows';
        if (/Macintosh/.test(ua)) return 'mac';
        return /Linux/.test(ua) ? 'linux' : null;
    }

    /* The server asks this only where the app depends on the device's own decoder. No answer counts as no. */
    function askDecoder(q) {
        var no = { Supported: false, Efficient: false };
        if (!navigator.mediaCapabilities || !navigator.mediaCapabilities.decodingInfo) return Promise.resolve(no);
        return navigator.mediaCapabilities.decodingInfo({
            type: 'file', video: { contentType: q.ContentType, width: q.Width, height: q.Height, bitrate: q.Bitrate, framerate: q.Framerate }
        }).then(function (r) { return { Supported: !!r.supported, Efficient: !!r.powerEfficient }; }, function () { return no; });
    }

    /* loaded by the settings page, only for its preview */
    if (!document.currentScript || !document.currentScript.hasAttribute('data-mki-app-hint-injected')) return;
    /* inside an app the web client runs with a NativeShell */
    var device = window.NativeShell ? null : platform();
    if (!device) return;

    var run = null, shown = null;

    function api() { return window.ApiClient; }
    function signedIn() { var a = api(); return !!(a && a.accessToken && a.accessToken() && a.getCurrentUserId && a.getCurrentUserId()); }
    function post(path, body, json) {
        var a = api(), opts = { type: 'POST', url: a.getUrl('MkiAppHint/' + path), data: JSON.stringify(body), contentType: 'application/json' };
        if (json) opts.dataType = 'json';
        return a.ajax(opts);
    }
    function seen(what) { post('Seen', { What: what }).then(null, function () { /* at worst it shows once more */ }); }

    function playing() {
        var v = document.querySelector('.videoPlayerContainer video');
        return v && v.currentSrc && !v.ended && /^#\/video/.test(location.hash) ? v : null;
    }

    function ask(decoder) {
        var mine = run;
        mine.busy = true;
        post('Check', { Platform: device, Decoder: decoder || null }, true).then(function (r) {
            mine.busy = false;
            if (mine !== run || !r) return;
            if (r.Answer === 'ask' && !decoder) return askDecoder(r.Question).then(function (d) { if (mine === run) ask(d); });
            if (r.Answer !== 'wait') mine.done = true;
            if (r.Answer === 'show') show(r);
        }).then(null, function () { mine.busy = false; /* asked again at the next step */ });
    }

    /* once a second while a video plays; each video is asked about until there is an answer, a few times at most */
    function tick() {
        var v = playing();
        if (!v) { run = null; hide(); return; }
        if (!run || run.src !== v.currentSrc) { run = { src: v.currentSrc, seconds: 0, asked: 0, busy: false, done: !signedIn() }; hide(); }
        /* an iPhone's own full screen and picture-in-picture cover the page: wait until the card can be seen */
        if (run.done || run.busy || v.paused || document.hidden || v.webkitDisplayingFullscreen || document.pictureInPictureElement === v) return;
        run.seconds++;
        if (run.seconds >= ASK_AT[run.asked]) { run.asked++; ask(); }
        if (run.asked >= ASK_AT.length && !run.busy) run.done = true;
    }

    function show(r) {
        hide();
        var timer = 0, c = card({
            appName: r.AppName, link: r.Link, note: r.Note, message: r.Message, server: api().serverAddress(), mobile: device === 'ios' || device === 'android',
            onGet: function () { seen('opened'); opened = true; clearTimeout(timer); },
            onNever: function () { seen('never'); hide(); },
            onClose: hide
        }), opened = false;
        function start() { clearTimeout(timer); if (!opened) timer = setTimeout(function () { if (shown === c) hide(); }, STAYS); }
        c.addEventListener('pointerenter', function () { clearTimeout(timer); });
        c.addEventListener('pointerleave', start);
        c.addEventListener('focusin', function () { clearTimeout(timer); });
        c.addEventListener('focusout', start);
        document.body.appendChild(c);
        shown = c;
        void c.offsetWidth;
        c.classList.add('is-on');
        start();
        seen('shown');
    }

    function hide() {
        var c = shown;
        if (!c) return;
        shown = null;
        c.classList.remove('is-on');
        setTimeout(function () { c.remove(); }, 300);
    }

    setInterval(tick, 1000);
})();
