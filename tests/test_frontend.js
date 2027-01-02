const fs = require('fs');
const path = require('path');

const root = path.resolve(__dirname, '..');
let passed = 0;
let failed = 0;

function check(name, cond, detail) {
  if (cond) {
    passed++;
    console.log('PASS: ' + name);
  } else {
    failed++;
    console.log('FAIL: ' + name + (detail ? ' (' + detail + ')' : ''));
  }
}

function checkScripts(fileName) {
  const html = fs.readFileSync(path.join(root, fileName), 'utf8');
  const re = /<script(\s[^>]*)?>([\s\S]*?)<\/script>/gi;
  let m;
  let idx = 0;
  let count = 0;
  while ((m = re.exec(html))) {
    idx++;
    const attrs = m[1] || '';
    if (/src=/i.test(attrs) || /type\s*=\s*['"]?module/i.test(attrs)) continue;
    count++;
    try {
      new Function(m[2]);
      check(`${fileName} classic script #${idx} parses`, true);
    } catch (e) {
      check(`${fileName} classic script #${idx} parses`, false, e.message);
    }
  }
  check(`${fileName} has classic scripts`, count > 0, `found ${count}`);
  return html;
}

const tvkk = checkScripts('tvkk.html');
checkScripts('remote.html');

// Verify escapeHtml and safeImgSrc behavior and placement (before main app DOMContentLoaded)
const escMatch = tvkk.match(/function escapeHtml\(val\)[\s\S]*?\n    \}/);
const safeMatch = tvkk.match(/function safeImgSrc\(src\)[\s\S]*?\n    \}/);
const mainDomIdx = tvkk.indexOf("document.addEventListener('DOMContentLoaded'", tvkk.indexOf('window.soundManager = soundManager;'));
check('tvkk.html defines global escapeHtml before main DOMContentLoaded',
  !!escMatch && mainDomIdx > 0 && tvkk.indexOf('function escapeHtml(') < mainDomIdx);
check('tvkk.html defines global safeImgSrc before main DOMContentLoaded',
  !!safeMatch && mainDomIdx > 0 && tvkk.indexOf('function safeImgSrc(') < mainDomIdx);

if (escMatch && safeMatch) {
  const { escapeHtml, safeImgSrc } = new Function(
    escMatch[0] + '\n' + safeMatch[0] + '\nreturn { escapeHtml, safeImgSrc };'
  )();
  check('escapeHtml neutralizes script tags',
    escapeHtml('<script>alert(1)</script>') === '&lt;script&gt;alert(1)&lt;/script&gt;');
  check('escapeHtml escapes quotes and ampersand',
    escapeHtml('"\'&<>') === '&quot;&#39;&amp;&lt;&gt;');
  check('safeImgSrc blocks javascript: URLs', safeImgSrc('javascript:alert(1)') === '');
  check('safeImgSrc blocks vbscript: URLs', safeImgSrc('vbscript:msgbox(1)') === '');
  check('safeImgSrc blocks data:text/html URLs', safeImgSrc('data:text/html,<svg onload=alert(1)>') === '');
  check('safeImgSrc allows base64 PNG data URLs',
    safeImgSrc('data:image/png;base64,iVBORw0KGgo=').startsWith('data:image/png;base64,'));
  check('safeImgSrc allows https URLs', safeImgSrc('https://example.com/a.png') === 'https://example.com/a.png');
  check('safeImgSrc allows relative asset paths', safeImgSrc('assets/default_app.png') === 'assets/default_app.png');
}

// Verify Remove Lock Google Auth wiring & 5/day forgot password quota references
check('tvkk.html tracks pendingResetAction', tvkk.includes("let pendingResetAction = 'reset_pwd';"));
check('tvkk.html wires firebase_get_reset_quota', tvkk.includes('firebase_get_reset_quota:'));
check('tvkk.html wires firebase_google_reset_verify', tvkk.includes('firebase_google_reset_verify:'));

// Verify wallpaper startup loader: fallback paths exist, DOM-ready deferral, CSS URL escaping
const dwMatch = tvkk.match(/const defaultWalls = \[([\s\S]*?)\];/);
check('tvkk.html defines defaultWalls array', !!dwMatch);
if (dwMatch) {
  const paths = [...dwMatch[1].matchAll(/'([^']+)'/g)].map(m => m[1]);
  check('defaultWalls has at least 1 entry', paths.length > 0, `found ${paths.length}`);
  const missing = paths.filter(p => !fs.existsSync(path.join(root, p)));
  check('every defaultWalls image exists on disk', missing.length === 0, missing.join(', '));
}
check('tvkk.html defers wallpaper apply until DOMContentLoaded if #dynamic-bg is missing',
  tvkk.includes('pendingWallpaperUrl') && tvkk.includes("addEventListener('DOMContentLoaded'"));
check('tvkk.html allows real backend list to override fallback',
  tvkk.includes('if (isFallback && backendListReceived) return;'));
check('tvkk.html defines formatCssBgUrl escaping',
  tvkk.includes('function formatCssBgUrl('));
check('tvkk.html syncs live Alt+Tab rects to host overlay',
  tvkk.includes('alttab_rects:') && tvkk.includes('alttab_hide') && tvkk.includes('scheduleAltTabRectSync'));

// Verify viewport-aware hero sizing, scroll margins, and post-reset selection stability
check('tvkk.html anchors first tile box to bottom via calc(100vh - ...)',
  /\.light-mode\s+#hero-section\s*\{[^}]*height:\s*max\(248px,\s*calc\(100vh\s*-/s.test(tvkk));
check('tvkk.html sets scroll-margin-top on recent and apps sections',
  tvkk.includes('#apps-section') && tvkk.includes('scroll-margin-top: 96px'));
check('tvkk.html disables automatic scrollRestoration',
  tvkk.includes("history.scrollRestoration = 'manual'"));
check('tvkk.html uses preventScroll when refocusing body',
  tvkk.includes('document.body.focus({ preventScroll: true })'));
check('tvkk.html re-applies selection after ensurePinnedApps renders',
  /window\.ensurePinnedApps[\s\S]{0,1800}?renderCustomApps\(\);\s*if \(typeof updateSelection === 'function'\)/.test(tvkk));
check('tvkk.html includes System Tray button and modal',
  tvkk.includes('id="tray-btn"') && tvkk.includes('id="tray-modal"') && tvkk.includes('window.updateTrayApps'));
check('assets/qrious.min.js exists for Remote QR modal',
  fs.existsSync(path.join(root, 'assets', 'qrious.min.js')));

// Verify dynamic hero greeting variants (Hi, Keep thriving, Keep shining, Continue <app>, time-based)
const greetMatch = tvkk.match(/window\.getMostRecentAppName = function\(\)[\s\S]*?return name \? `\$\{greeting\}, \$\{name\}` : `\$\{greeting\},`;\s*\};/);
check('tvkk.html defines dynamic hero greeting helpers', !!greetMatch);
if (greetMatch) {
  const runGreeting = (mode, recentAppsValue, username) => {
    const windowObj = { _heroGreetingMode: mode };
    const ls = {
      getItem: (k) => (k === 'recentApps' ? recentAppsValue : null)
    };
    const fn = new Function('window', 'localStorage', greetMatch[0] + '\nreturn window.getTimeBasedGreeting;');
    const getGreeting = fn(windowObj, ls);
    return getGreeting(username);
  };
  check('greeting supports Hi, username', runGreeting('hi', null, 'prayasexe') === 'Hi, prayasexe');
  check('greeting supports Keep thriving, username', runGreeting('thriving', null, 'prayasexe') === 'Keep thriving, prayasexe');
  check('greeting supports Keep shining, username', runGreeting('shining', null, 'prayasexe') === 'Keep shining, prayasexe');
  check('greeting supports Continue watching 🎬', runGreeting('watching', null, 'prayasexe') === 'Continue watching 🎬');
  check('greeting supports Continue <most recent app>',
    runGreeting('continue', JSON.stringify([{ name: 'Playnite' }, { name: 'VacuumTube' }]), 'prayasexe') === 'Continue Playnite');
  check('greeting falls back to time-based if recentApps is empty',
    /^Good (morning|afternoon|evening|night), prayasexe$/.test(runGreeting('continue', '[]', 'prayasexe')));
}

console.log(`\nSummary: ${passed} passed, ${failed} failed`);
process.exit(failed === 0 ? 0 : 1);
