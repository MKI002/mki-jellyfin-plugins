/* Example data for the MKI 4K Access demo: a household's users with drawn profile pictures, and a small 4K collection. */
(function () {
  'use strict';
  var ID = '5d0c7e52-8f0b-4b7e-9a63-2c1f4e7ab946';
  MkiDemo.plugin(ID, { Enabled: true, Choices: [{ UserId: 'a1000000-0000-4000-8000-000000000004', Allowed: true }] });

  var users = [
    { Name: 'Alex', Admin: true, c: ['#FF8A5B', '#7B2FF7'], face: 0 },
    { Name: 'Guest', Disabled: true },
    { Name: 'Jordan', c: ['#19D3DA', '#1B3A93'], face: 1 },
    { Name: 'Kim', c: ['#F9D423', '#E0457B'], face: 2 },
    { Name: 'Robin', c: ['#7BE495', '#1F7A8C'], face: 3 },
    { Name: 'Sam', c: ['#C471F5', '#FA71CD'], face: 0 }
  ];
  users.forEach(function (u, i) { u.Id = 'a1000000-0000-4000-8000-00000000000' + (i + 1); });
  var only = ['Glass Meridian (2024)', 'Harbor Lights S01E03', 'The Cartographer (2023)'];
  var checkedAt = new Date(Date.now() - 42 * 60000).toISOString();

  /* a plain head and shoulders on a gradient, with one of four hair shapes */
  var HAIR = ['<path d="M28 44a22 22 0 0 1 44 0c-8-9-20-4-27-11-4 7-10 9-17 11z"/>', '<path d="M27 52V42a23 23 0 0 1 46 0v10c-3-12-7-16-23-16s-20 4-23 16z"/>',
    '<path d="M26 66V42a24 24 0 0 1 48 0v24c-5-8-5-18-7-26-10 1-25-1-31-5-3 9-5 21-10 31z"/>', '<circle cx="50" cy="21" r="8"/><path d="M29 42a21 21 0 0 1 42 0c-9-7-33-7-42 0z"/>'];
  function portrait(u) {
    return 'data:image/svg+xml,' + encodeURIComponent('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100"><defs><linearGradient id="g" x2="1" y2="1"><stop stop-color="' + u.c[0] + '"/><stop offset="1" stop-color="' + u.c[1] + '"/></linearGradient></defs>'
      + '<rect width="100" height="100" fill="url(#g)"/><path d="M14 104c2-24 18-30 36-30s34 6 36 30z" fill="#fff" opacity=".92"/><circle cx="50" cy="47" r="20" fill="#FFE3CF"/><g fill="#2A1B3D">' + HAIR[u.face] + '</g></svg>');
  }
  var getUrl = ApiClient.getUrl;
  ApiClient.getUrl = function (path, params) {
    var m = /^UserImage\?userId=([\w-]+)/.exec(path), u = m && users.filter(function (x) { return x.Id === m[1]; })[0];
    return u && u.c ? portrait(u) : getUrl.call(ApiClient, path, params);
  };

  function overview() {
    var c = MkiDemo.config(ID);
    return {
      People: users.map(function (u) {
        var x = (c.Choices || []).filter(function (y) { return y.UserId === u.Id; })[0], can = x ? x.Allowed : !!u.Admin;
        return { Id: u.Id, Name: u.Name, Admin: !!u.Admin, Disabled: !!u.Disabled, Image: u.c ? 'demo' : null, Blocked: c.Enabled === true && !can };
      }),
      Files: 86, Marked: c.Enabled ? 86 : 0, OnlyCount: only.length, Only: only, Busy: false, LastPass: checkedAt, Problem: null,
      MergeVersions: { Version: '1.6.0.0', Ready: true, Needed: '1.6.0' }
    };
  }
  MkiDemo.route('GET', /^MkiUhdAccess\/Overview$/, overview);
  MkiDemo.route('POST', /^MkiUhdAccess\/Check$/, function () { checkedAt = new Date().toISOString(); return overview(); });
})();
