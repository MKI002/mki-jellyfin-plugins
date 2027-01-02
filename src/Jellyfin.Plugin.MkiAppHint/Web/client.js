/* MKI App Hint: a small card in the web player that tells someone their video is being transcoded, but only when the
   app for their device would play it as it is. The server decides (it knows the file and why it is transcoded); this
   script says what kind of device it is, asks the browser about its decoder when the server wants to know, draws the
   card, and after "Get the app" starts the right download and shows what to do next. Only loaded while an administrator has the hint turned on, and never runs inside an app. */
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
        title: 'Get the {app} app',
        file: { windows: 'Open the file that is downloading now', mac: 'Open the downloaded file and drag the app into your Applications folder' },
        warn: {
            windows: 'The app is not signed, so Windows may show a blue warning. Click More info, then Run anyway.',
            mac: 'If your Mac blocks the app, open System Settings, then Privacy & Security, and click Open Anyway.'
        },
        again: 'Download didn\u2019t start? Click here',
        chip: 'Which chip does your Mac have?',
        chipHow: 'You can look it up under Apple menu, About This Mac.',
        arm: 'Apple (M1 or newer)', intel: 'Intel',
        install: 'Install the app',
        store: 'Copy address and open {store}',
        enter: 'Open the app and enter this address',
        signIn: 'Sign in as {user}', signInAny: 'Sign in',
        same: 'With the same password as here.',
        copy: 'Copy', copied: 'Copied',
        done: 'Back to the video', doneAny: 'Done'
    };
    /* seconds after the start at which the server is asked: Jellyfin needs a moment to know about a transcode */
    var ASK_AT = [6, 11, 18, 30], STAYS = 20000;
    /* the steps come back after a reload for this long: phones throw a page away while someone is in the store */
    var KEEP = 3600000, KEPT = 'mkiAppHintSteps';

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
        '.mkiah__get,.mkiah__quiet{box-sizing:border-box;min-height:40px;display:inline-flex;align-items:center;justify-content:center;margin:0;padding:.4em 1.1em;border:0;border-radius:.45em;font:inherit;font-weight:600;text-align:center;text-decoration:none;cursor:pointer}',
        '.mkiah__get,.mkiah a.mkiah__get{background:#0079a5;color:#fff}.mkiah__get:hover{background:#0089bb}',
        '.mkiah__quiet{padding:.4em .7em;background:none;color:rgba(255,255,255,.78);font-weight:400}.mkiah__quiet:hover{color:#fff;background:rgba(255,255,255,.08)}',
        '.mkiah a:focus-visible,.mkiah button:focus-visible{outline:2px solid #fff;outline-offset:2px}',
        /* the steps after "Get the app": large, in the middle, and there until someone closes them */
        '.mkiah-veil{position:fixed;inset:0;z-index:1200;display:flex;padding:1em;overflow:auto;background:rgba(0,0,0,.72)}',
        '.mkiah--steps{position:relative;top:auto;right:auto;left:auto;margin:auto;width:34em;max-width:100%;padding:1.5em 1.6em;background:#1b1b1e;font-size:1rem;opacity:1;transform:none}',
        '.mkiah__title{flex:1 1 auto;margin:0;font-size:1.45em;font-weight:700;line-height:1.25;color:#fff}',
        '.mkiah__list{list-style:none;margin:1.2em 0 0;padding:0;display:grid;gap:1.3em}',
        '.mkiah__list>li{display:flex;gap:.9em;align-items:flex-start;margin:0;padding:0}',
        '.mkiah__no{flex:none;display:grid;place-items:center;width:2em;height:2em;border-radius:50%;background:#0079a5;font-weight:700}',
        '.mkiah__step{flex:1 1 auto;min-width:0;padding-top:.2em}',
        '.mkiah__step>b{display:block;font-size:1.15em;font-weight:650;line-height:1.35}',
        '.mkiah__step p{margin:.35em 0 0;color:rgba(255,255,255,.78);font-size:.92em}',
        '.mkiah .mkiah__step a:not(.mkiah__get){display:inline-block;margin-top:.45em;color:#6fd0f2;font-size:.92em;text-decoration:underline}',
        '.mkiah__step .mkiah__acts{margin-top:.6em}',
        '.mkiah__addr{display:flex;flex-wrap:wrap;gap:.5em;align-items:center;margin-top:.6em;padding:.5em .5em .5em .9em;border-radius:.55em;background:rgba(255,255,255,.1)}',
        '.mkiah__addr b{flex:1 1 9em;min-width:0;font-size:1.15em;font-weight:700;overflow-wrap:anywhere;-webkit-user-select:all;user-select:all}',
        '.mkiah__end{display:flex;justify-content:flex-end;margin-top:1.5em}',
        '@media (max-width:40em){.mkiah{left:1.2em;right:1.2em;width:auto;max-width:none}.mkiah--steps{left:auto;right:auto;width:100%;padding:1.2em 1.1em}.mkiah__end .mkiah__get{width:100%}}',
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

    function frame(cls, label) {
        if (!document.getElementById('mkiahCss')) {
            var style = node('style', null, css); style.id = 'mkiahCss';
            document.head.appendChild(style);
        }
        var c = node('div', cls);
        c.setAttribute('aria-label', label);
        /* The player's own shortcuts (space, arrows, click to pause) must not react to the card. It also swallows the click
           a key press makes on anything it did not see the key for, so Enter and Space are handled here. */
        ['keydown', 'click', 'dblclick', 'wheel'].forEach(function (e) { c.addEventListener(e, function (ev) { ev.stopPropagation(); }); });
        c.addEventListener('keydown', function (ev) {
            var on = ev.target.closest('a,button');
            if (!on || ev.repeat || ev.ctrlKey || ev.altKey || ev.metaKey || (ev.key !== 'Enter' && ev.key !== ' ')) return;
            ev.preventDefault();
            if (on.mkiAct) on.mkiAct();
            if (on.href) window.open(on.href, '_blank', 'noopener,noreferrer');
        });
        return c;
    }
    function closer(onClose) { var x = button('mkiah__x', '\u00d7', function () { onClose(); }); x.setAttribute('aria-label', T.close); x.title = T.close; return x; }
    function link(cls, text, href, onClick) {
        var a = node('a', cls, text); a.href = href; a.target = '_blank'; a.rel = 'noopener noreferrer';
        if (onClick) { a.mkiAct = onClick; a.addEventListener('click', onClick); }
        return a;
    }

    /* o: { mobile, appName, message, onGet, onNever, onClose } */
    function card(o) {
        var c = frame('mkiah', T.get), row = node('div', 'mkiah__row'), pic = picture(o.mobile), acts = node('div', 'mkiah__acts');
        c.setAttribute('role', 'region');
        pic.setAttribute('aria-hidden', 'true');
        var text = node('p', 'mkiah__text', (o.message || T.appCan).split('{app}').join(o.appName));
        text.setAttribute('role', 'status');
        row.appendChild(pic); row.appendChild(text); row.appendChild(closer(o.onClose));
        acts.appendChild(button('mkiah__get', T.get, function () { o.onGet(); }));
        acts.appendChild(button('mkiah__quiet', T.never, function () { o.onNever(); }));
        c.appendChild(row); c.appendChild(acts);
        return c;
    }

    /* works on plain http too, where browsers offer no clipboard */
    function copy(text, host) {
        function old() {
            var t = node('textarea'); t.value = text; t.readOnly = true; t.style.cssText = 'position:fixed;top:0;left:0;opacity:0';
            host.appendChild(t); t.select();
            var ok = false; try { ok = document.execCommand('copy'); } catch (e) { /* the address can still be selected */ }
            t.remove();
            return ok;
        }
        if (navigator.clipboard && navigator.clipboard.writeText) return navigator.clipboard.writeText(text).then(function () { return true; }, old);
        return Promise.resolve(old());
    }

    /* What to do after "Get the app".
       o: { platform, appName, server, userName, link, store, file, files, video, download, onClose }
       file: the installer for this computer. Without one, but with files, the person is asked which chip the Mac has. */
    function steps(o) {
        var c = frame('mkiah mkiah--steps', T.title.replace('{app}', o.appName)), row = node('div', 'mkiah__row'), list = node('ol', 'mkiah__list'), end = node('div', 'mkiah__end');
        var title = node('h2', 'mkiah__title', T.title.replace('{app}', o.appName)), count = 0;
        function step(text) {
            var li = node('li'), no = node('span', 'mkiah__no', String(++count)), box = node('div', 'mkiah__step');
            no.setAttribute('aria-hidden', 'true');
            box.appendChild(node('b', null, text)); li.appendChild(no); li.appendChild(box); list.appendChild(li);
            return box;
        }
        var first = step(o.files ? T.file[o.platform] : T.install);
        function downloading() {
            first.textContent = '';
            first.appendChild(node('b', null, T.file[o.platform]));
            first.appendChild(node('p', null, T.warn[o.platform]));
            first.appendChild(link(null, T.again, o.file));
        }
        if (o.file) downloading();
        else if (o.files) {
            first.textContent = '';
            first.appendChild(node('b', null, T.chip)); first.appendChild(node('p', null, T.chipHow));
            var chips = node('div', 'mkiah__acts');
            ['arm', 'intel'].forEach(function (k) {
                chips.appendChild(button('mkiah__get', T[k], function () { o.file = o.files[k]; downloading(); o.download(o.file); first.querySelector('a').focus(); }));
            });
            first.appendChild(chips);
        } else {
            var go = node('div', 'mkiah__acts');
            go.appendChild(link('mkiah__get', T.store.replace('{store}', o.store), o.link, function () { copied(); }));
            first.appendChild(go);
        }
        var addr = node('div', 'mkiah__addr'), get = button('mkiah__quiet', T.copy, function () { copied(); });
        function copied() { copy(o.server, c).then(function (ok) { if (ok) get.textContent = T.copied; }); }
        addr.appendChild(node('b', null, o.server)); addr.appendChild(get);
        step(T.enter).appendChild(addr);
        step(o.userName ? T.signIn.replace('{user}', o.userName) : T.signInAny).appendChild(node('p', null, T.same));
        row.appendChild(title); row.appendChild(closer(o.onClose));
        end.appendChild(button(o.file || o.files ? 'mkiah__get' : 'mkiah__quiet', o.video ? T.done : T.doneAny, function () { o.onClose(); }));
        c.appendChild(row); c.appendChild(list); c.appendChild(end);
        return c;
    }

    window.MkiAppHint = { card: card, steps: steps };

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

    /* Which of the installers fits: 'x64' or 'x86', 'arm' or 'intel'. Null where a Mac's browser keeps it to itself (Safari). */
    function build() {
        if (device === 'windows') return Promise.resolve(/Win64|WOW64|x64/.test(navigator.userAgent) ? 'x64' : 'x86');
        function byGraphics() {
            try {
                var gl = document.createElement('canvas').getContext('webgl'), info = gl.getExtension('WEBGL_debug_renderer_info');
                var name = String(gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER));
                return /Apple M\d/.test(name) ? 'arm' : /Intel|AMD|Radeon|NVIDIA|GeForce/i.test(name) ? 'intel' : null;
            } catch (e) { return null; }
        }
        var data = navigator.userAgentData;
        if (!data || !data.getHighEntropyValues) return Promise.resolve(byGraphics());
        return data.getHighEntropyValues(['architecture']).then(function (v) { return v.architecture === 'arm' ? 'arm' : v.architecture === 'x86' ? 'intel' : byGraphics(); }, byGraphics);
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

    var run = null, shown = null, open = null, lastVideo = null;

    function api() { return window.ApiClient; }
    function signedIn() { var a = api(); return !!(a && a.accessToken && a.accessToken() && a.getCurrentUserId && a.getCurrentUserId()); }
    function post(path, body, json) {
        var a = api(), opts = { type: 'POST', url: a.getUrl('MkiAppHint/' + path), data: JSON.stringify(body), contentType: 'application/json' };
        if (json) opts.dataType = 'json';
        return a.ajax(opts);
    }
    function seen(what, video) { post('Seen', { What: what, Video: video || null }).then(null, function () { /* at worst it shows once more */ }); }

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
        if (!/^#\/video/.test(location.hash)) lastVideo = null;
        if (open) return;
        if (!v) { run = null; hide(); return; }
        if (!run || run.src !== v.currentSrc) { run = { src: v.currentSrc, seconds: 0, asked: 0, busy: false, done: !signedIn() }; hide(); }
        /* an iPhone's own full screen and picture-in-picture cover the page: wait until the card can be seen */
        if (run.done || run.busy || v.paused || document.hidden || v.webkitDisplayingFullscreen || document.pictureInPictureElement === v) return;
        run.seconds++;
        if (run.seconds >= ASK_AT[run.asked]) { run.asked++; ask(); }
        if (run.asked >= ASK_AT.length && !run.busy) run.done = true;
    }

    function show(r) {
        /* Seeking or another subtitle can start the transcode anew: that is still the same playback. */
        if (r.Video === lastVideo) return;
        lastVideo = r.Video;
        hide();
        var timer = 0, c = card({
            appName: r.AppName, message: r.Message, mobile: device === 'ios' || device === 'android',
            onGet: function () { seen('opened'); hide(); get(r); },
            onNever: function () { seen('never'); hide(); },
            onClose: hide
        });
        function start() { clearTimeout(timer); timer = setTimeout(function () { if (shown === c) hide(); }, STAYS); }
        c.addEventListener('pointerenter', function () { clearTimeout(timer); });
        c.addEventListener('pointerleave', start);
        c.addEventListener('focusin', function () { clearTimeout(timer); });
        c.addEventListener('focusout', start);
        document.body.appendChild(c);
        shown = c;
        void c.offsetWidth;
        c.classList.add('is-on');
        start();
        seen('shown', r.Video);
    }

    /* The browser saves the file without leaving the page: a new tab would flash up, and a link in this one would stop the video. */
    function download(url) {
        var f = node('iframe'); f.hidden = true; f.src = url;
        document.body.appendChild(f);
        setTimeout(function () { f.remove(); }, 60000);
    }

    function get(r) {
        var o = { platform: device, appName: r.AppName, userName: r.UserName, server: api().serverAddress(), link: r.Link, store: r.Store, files: r.Downloads };
        if (!o.files) { openSteps(o); return; }
        build().then(function (b) {
            o.file = b ? o.files[b] : null;
            openSteps(o);
            if (o.file) download(o.file);
        });
    }

    function keep(o) {
        try { if (o) sessionStorage.setItem(KEPT, JSON.stringify({ At: Date.now(), Steps: o })); else sessionStorage.removeItem(KEPT); } catch (e) { /* only missed after a reload */ }
    }

    function openSteps(o) {
        if (open) return;
        var v = playing(), paused = !!v && !v.paused, veil = node('div', 'mkiah-veil'), before = document.activeElement;
        if (paused) v.pause();
        o.video = !!v;
        keep(o);
        o.download = function (url) { keep(o); download(url); };
        o.onClose = function () {
            keep(null); veil.remove(); open = null;
            if (before && before.isConnected) before.focus();
            if (paused && playing() === v) v.play();
        };
        var c = steps(o);
        c.setAttribute('role', 'dialog'); c.setAttribute('aria-modal', 'true'); c.tabIndex = -1;
        veil.addEventListener('keydown', function (ev) {
            if (ev.key === 'Escape') { ev.preventDefault(); ev.stopPropagation(); o.onClose(); return; }
            if (ev.key !== 'Tab') return;
            var all = c.querySelectorAll('a,button'), edge = ev.shiftKey ? all[0] : all[all.length - 1];
            if (document.activeElement === edge || (ev.shiftKey && document.activeElement === c)) { ev.preventDefault(); all[ev.shiftKey ? all.length - 1 : 0].focus(); }
        }, true);
        ['click', 'dblclick', 'wheel'].forEach(function (e) { veil.addEventListener(e, function (ev) { ev.stopPropagation(); }); });
        veil.appendChild(c); document.body.appendChild(veil);
        open = veil;
        c.focus();
    }

    function reopen() {
        try {
            var k = JSON.parse(sessionStorage.getItem(KEPT) || 'null');
            if (k && Date.now() - k.At < KEEP) openSteps(k.Steps);
        } catch (e) { keep(null); }
    }

    function hide() {
        var c = shown;
        if (!c) return;
        shown = null;
        c.classList.remove('is-on');
        setTimeout(function () { c.remove(); }, 300);
    }

    reopen();
    setInterval(tick, 1000);
})();
