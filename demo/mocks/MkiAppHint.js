/* Example data for the MKI App Hint demo: a few made-up people and playbacks. */
(function () {
  'use strict';
  var ID = '07764254-c534-4789-8543-9fca8fc3cc37', MIN = 6e4, DAY = 864e5;
  MkiDemo.plugin(ID, { Audience: 'Everyone', Repeat: 'Days', DaysBetween: 7, Message: '' });
  MkiDemo.serve('MkiAppHint/client.js', 'MkiAppHint/client.js');

  var people = [
    { Name: 'Alex', LastShown: MkiDemo.ago(26 * MIN), LastOpened: MkiDemo.ago(25 * MIN), Shown: 1, Never: false },
    { Name: 'Robin', LastShown: MkiDemo.ago(2 * DAY), Shown: 2, Never: false },
    { Name: 'Sam', LastShown: MkiDemo.ago(9 * DAY), Shown: 1, Never: true }
  ];
  function check(ago, user, device, platform, item, code, reasons) { return { At: MkiDemo.ago(ago), UserName: user, DeviceName: device, Platform: platform, ItemName: item, Code: code, Reasons: reasons || [] }; }
  var checks = [
    check(26 * MIN, 'Alex', 'Firefox', 'windows', 'Harbor Lights', 'show', ['VideoRangeTypeNotSupported']),
    check(95 * MIN, 'Kim', 'Chrome Android', 'android', 'Paper Planes \u00b7 The Long Way Home', 'show', ['AudioCodecNotSupported', 'AudioChannelsNotSupported']),
    check(4 * 60 * MIN, 'Jordan', 'Edge Chromium', 'windows', 'Nine Winters', 'copied', ['AudioCodecNotSupported']),
    check(7 * 60 * MIN, 'Kim', 'Chrome Android', 'android', 'Glass Mountain', 'bitrate', ['ContainerBitrateExceedsLimit'])
  ];
  var files = 'https://github.com/jellyfin/jellyfin-desktop/releases/download/v1.12.0/JellyfinMediaPlayer-1.12.0-';
  MkiDemo.route('GET', /^MkiAppHint\/Overview$/, function () {
    return {
      People: people, Checks: checks, WebClientProblem: false,
      Apps: [
        { Platform: 'windows', Name: 'Jellyfin', Link: '', Store: '', Downloads: { x64: files + 'windows-x64.exe', x86: files + 'windows-x86.exe' } },
        { Platform: 'android', Name: 'Jellyfin', Link: 'https://play.google.com/store/apps/details?id=org.jellyfin.mobile', Store: 'Google Play' },
        { Platform: 'ios', Name: 'Swiftfin', Link: 'https://apps.apple.com/app/swiftfin/id1604098728', Store: 'the App Store' }
      ]
    };
  });
  MkiDemo.route('POST', /^MkiAppHint\/Reset$/, function () { people = []; });
})();
