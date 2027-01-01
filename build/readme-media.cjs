// Makes the pictures and the clip the README shows (docs/readme), from the settings page demos.
//   node build/readme-media.cjs            everything
//   node build/readme-media.cjs --stills   leave the clip as it is
//   node build/readme-media.cjs --clip     only the clip
// Needs Python 3 (to build the demo site, which fetches its fonts from npm), Node with Playwright
// and Chromium, and ffmpeg with libwebp for the clip. All data shown is the made-up example data
// in demo/mocks.
const { chromium } = require("playwright");
const { execFileSync } = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");

const ROOT = path.resolve(__dirname, "..");
const SRC = path.join(ROOT, "docs", "readme", "src");
const OUT = path.join(ROOT, "docs", "readme");
const WORK = fs.mkdtempSync(path.join(os.tmpdir(), "mki-readme-"));
const SITE = path.join(WORK, "site");
const RAW = path.join(WORK, "raw");
const PAD = 10; // room around a card, in CSS pixels

// The built demo site is handed to the browser straight from disk under made-up addresses, so
// no server has to run: the demos under one, the layout pages with their raw pictures under another.
const DEMO = "https://mki.invalid/";
const LAYOUT = "https://layout.invalid/";
function serve(root, extra = {}) {
  return (route) => {
    const rel = decodeURIComponent(new URL(route.request().url()).pathname);
    for (const [prefix, dir] of Object.entries(extra)) {
      if (rel.startsWith(prefix)) return route.fulfill({ path: path.join(dir, rel.slice(prefix.length)) });
    }
    let file = path.join(root, rel);
    if (fs.existsSync(file) && fs.statSync(file).isDirectory()) file = path.join(file, "index.html");
    if (!file.startsWith(root + path.sep) || !fs.existsSync(file)) return route.fulfill({ status: 404, body: "" });
    return route.fulfill({ path: file });
  };
}

// A drawn pointer, since a headless browser has none: a ring that shrinks while pressed.
const POINTER = () => {
  const make = () => {
    const c = document.createElement("div");
    c.style.cssText = "position:fixed;left:0;top:0;width:22px;height:22px;margin:-11px 0 0 -11px;border-radius:50%;background:rgba(255,255,255,.2);border:1.5px solid rgba(255,255,255,.85);z-index:99999;pointer-events:none;transform:translate(-50px,-50px);transition:width .12s,height .12s,margin .12s,background .12s";
    document.body.appendChild(c);
    addEventListener("mousemove", (e) => { c.style.transform = `translate(${e.clientX}px,${e.clientY}px)`; }, true);
    addEventListener("mousedown", () => { c.style.width = c.style.height = "15px"; c.style.margin = "-7.5px 0 0 -7.5px"; c.style.background = "rgba(0,229,255,.6)"; }, true);
    addEventListener("mouseup", () => { c.style.width = c.style.height = "22px"; c.style.margin = "-11px 0 0 -11px"; c.style.background = "rgba(255,255,255,.2)"; }, true);
  };
  if (document.body) make(); else document.addEventListener("DOMContentLoaded", make);
};

async function open(browser, { width, height, scale = 2, pointer = false }) {
  const ctx = await browser.newContext({ viewport: { width, height }, deviceScaleFactor: scale, locale: "en-GB", colorScheme: "dark" });
  if (pointer) await ctx.addInitScript(POINTER);
  await ctx.route(DEMO + "**", serve(SITE));
  const page = await ctx.newPage();
  const go = async (name, wait = 2200) => { await page.goto(DEMO + name + ".html"); await page.waitForTimeout(wait); };
  const tab = async (text) => { await page.locator("[role=tab],.mk-tab").filter({ hasText: text }).first().click(); await page.waitForTimeout(1000); };
  return { ctx, page, go, tab };
}

// The cards with these titles, with a little of the page around them.
async function clip(page, name, titles, { maxHeight } = {}) {
  const box = await page.evaluate((wanted) => {
    let x0 = 1e9, y0 = 1e9, x1 = -1e9, y1 = -1e9;
    for (const title of wanted) {
      const h = [...document.querySelectorAll(".mk-card__title")].find((el) => el.textContent.trim() === title && el.getBoundingClientRect().height > 0);
      if (!h) throw new Error("no card is called " + title);
      const b = h.closest(".mk-card").getBoundingClientRect();
      x0 = Math.min(x0, b.left); y0 = Math.min(y0, b.top + scrollY); x1 = Math.max(x1, b.right); y1 = Math.max(y1, b.bottom + scrollY);
    }
    return { x0, y0, x1, y1 };
  }, titles);
  const width = Math.round(box.x1 - box.x0 + 2 * PAD);
  const height = Math.round(Math.min(box.y1 - box.y0 + 2 * PAD, maxHeight || 1e9));
  await page.screenshot({ path: path.join(RAW, name + ".png"), fullPage: true, clip: { x: Math.round(box.x0 - PAD), y: Math.round(box.y0 - PAD), width, height } });
  return { width, fade: !!maxHeight };
}

// The banner preview shuffles its list. This stops it on one warm-coloured title, so the picture
// is the same on every run.
async function pickSlide(page) {
  await page.locator("#mhPlay").click();
  await page.locator(".mh-onair__t", { hasText: "Paper Moon Harbor" }).click();
  await page.waitForTimeout(1800);
}

async function stills(browser) {
  const s = await open(browser, { width: 1280, height: 1400 });
  const sizes = {};
  await s.go("mediahero", 3000);
  await pickSlide(s.page);
  sizes.mediahero = await clip(s.page, "mediahero", ["Live preview"]);
  await s.go("mergeversions");
  sizes.mergeversions = await clip(s.page, "mergeversions", ["How a merge works", "Options"]);
  await s.go("seerrbridge");
  await s.tab("Menu & search");
  sizes.seerrbridge = await clip(s.page, "seerrbridge", ["Requests button"]);
  await s.go("passwordpolicy");
  await s.tab("Profiles");
  sizes.passwordpolicy = await clip(s.page, "passwordpolicy", ["Profile for all users"]);
  await s.go("continuewatching");
  sizes.continuewatching = await clip(s.page, "continuewatching", ["Remove button", "Auto cleanup"]);
  await s.go("screenfit");
  sizes.screenfit = await clip(s.page, "screenfit", ["Devices"], { maxHeight: 560 });
  await s.go("apphint");
  sizes.apphint = await clip(s.page, "apphint", ["The hint", "Preview"]);
  // The sign-in showcase in each of its four styles.
  await s.go("loginshowcase");
  for (const style of ["PosterWall", "Spotlight", "Horizon", "Mosaic"]) {
    await s.page.locator(`.mk-opt:has(input[name="lsStyle"][value="${style}"])`).click();
    await s.page.locator("#lsScreen").evaluate((el) => el.scrollIntoView({ block: "center" }));
    await s.page.waitForTimeout(3500);
    await s.page.locator("#lsScreen").screenshot({ path: path.join(RAW, `style-${style}.png`) });
  }
  await s.ctx.close();

  const ctx = await browser.newContext({ viewport: { width: 1400, height: 1000 }, deviceScaleFactor: 2 });
  await ctx.route(LAYOUT + "**", serve(SRC, { "/raw/": RAW, "/fonts/": path.join(SITE, "fonts") }));
  const page = await ctx.newPage();
  const lay = async (file, out, scale = "device") => {
    await page.goto(LAYOUT + file);
    await page.waitForLoadState("networkidle");
    await page.evaluate(() => document.fonts.ready);
    await page.locator("#c").screenshot({ path: path.join(OUT, out), omitBackground: true, scale });
  };
  await lay("styles.html", "loginshowcase.png");
  await lay("social.html", "social-preview.png", "css"); // GitHub wants exactly 1280 x 640
  for (const [name, size] of Object.entries(sizes)) {
    await lay(`panel.html?src=${name}&w=${size.width}${size.fade ? "&fade=1" : ""}`, name + ".png");
  }
  await ctx.close();
}

// The clip is filmed at twice the size of the window, frame by frame, and stored as animated
// WebP. A screen recording at normal size turned into a GIF came out blurry and speckled: a GIF
// holds 256 colours and has to fake the rest with dots. WebP keeps every colour.
const FILM = 2; // device pixels per CSS pixel while filming
const CLIP_WIDTH = 1760; // the README column is about 880 wide, so this is sharp on a 2x screen
const CLIP_FPS = 20;

// Chromium only hands out frames at the real screen density, not at an emulated one, so the
// browser that films is started with that density (see tour) and its page is opened without one.
async function film(page, { width, height }) {
  const dir = fs.mkdtempSync(path.join(WORK, "frames-"));
  const frames = [];
  const cdp = await page.context().newCDPSession(page);
  cdp.on("Page.screencastFrame", (e) => {
    const file = path.join(dir, String(frames.length).padStart(5, "0") + ".jpg");
    fs.writeFileSync(file, Buffer.from(e.data, "base64"));
    frames.push({ file, at: e.metadata.timestamp });
    cdp.send("Page.screencastFrameAck", { sessionId: e.sessionId }).catch(() => {});
  });
  await cdp.send("Page.startScreencast", { format: "jpeg", quality: 95, everyNthFrame: 1, maxWidth: width * FILM, maxHeight: height * FILM });
  return async () => {
    await page.waitForTimeout(150);
    await cdp.send("Page.stopScreencast");
    return frames;
  };
}

// Frames arrive only when the page changes, each with its own time, so ffmpeg is told how long
// every one stays up and evens them out to a steady rate.
function webp(frames, out, quality = 80) {
  const list = path.join(path.dirname(frames[0].file), "list.txt");
  const lines = ["ffconcat version 1.0"];
  frames.forEach((f, i) => {
    const next = frames[i + 1];
    lines.push(`file '${f.file}'`, `duration ${(next ? Math.max(next.at - f.at, 0.001) : 1.2).toFixed(4)}`);
  });
  lines.push(`file '${frames[frames.length - 1].file}'`);
  fs.writeFileSync(list, lines.join("\n") + "\n");
  execFileSync("ffmpeg", ["-y", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", list, "-vf", `fps=${CLIP_FPS},scale=${CLIP_WIDTH}:-2:flags=lanczos`,
    "-c:v", "libwebp_anim", "-lossless", "0", "-q:v", String(quality), "-compression_level", "6", "-loop", "0", path.join(OUT, out)]);
}

async function tour() {
  const browser = await chromium.launch({ args: [`--force-device-scale-factor=${FILM}`] });
  const size = { width: 1280, height: 800 };
  const s = await open(browser, { ...size, scale: undefined, pointer: true });
  const { page } = s;
  const press = async (locator, after) => {
    const b = await locator.boundingBox();
    await page.mouse.move(b.x + b.width / 2, b.y + b.height / 2, { steps: 18 });
    await page.mouse.down(); await page.waitForTimeout(90); await page.mouse.up();
    await page.waitForTimeout(after);
  };
  const nav = (slug, after) => press(page.locator(`.demo-drawer__link[href="${slug}.html"]`), after);
  await s.go("mediahero", 2500);
  await pickSlide(page);
  await page.mouse.move(700, 300);
  const stop = await film(page, size);
  await page.mouse.move(640, 620, { steps: 25 });
  await page.waitForTimeout(1200);
  await press(page.locator("#mhNextSlide"), 1500);
  await press(page.locator("[role=tab],.mk-tab").filter({ hasText: "Look" }).first(), 1200);
  await press(page.locator(".mk-opt").filter({ hasText: "Poster left" }).first(), 1700);
  await press(page.locator(".mk-opt").filter({ hasText: "Centered" }).first(), 1700);
  await nav("loginshowcase", 2600);
  await page.mouse.wheel(0, 330);
  await page.waitForTimeout(500);
  await page.mouse.move(700, 420, { steps: 15 });
  await page.waitForTimeout(1200);
  await page.mouse.wheel(0, 560);
  await page.waitForTimeout(500);
  await press(page.locator(".mk-opt").filter({ hasText: "Poster Wall" }).first(), 500);
  await page.mouse.wheel(0, -560);
  await page.waitForTimeout(2600);
  await nav("screenfit", 1000);
  await page.mouse.wheel(0, 620);
  await page.waitForTimeout(1800);
  webp(await stop(), "tour.webp");
  await s.ctx.close();
  await browser.close();
}

(async () => {
  execFileSync("python3", [path.join(ROOT, "build", "demo.py"), "--out", SITE, "--fetch-fonts"], { stdio: "inherit" });
  fs.mkdirSync(RAW, { recursive: true });
  if (!process.argv.includes("--clip")) {
    const browser = await chromium.launch();
    await stills(browser);
    await browser.close();
  }
  if (!process.argv.includes("--stills")) await tour();
  // KEEP_WORK=1 leaves the raw pictures and the filmed frames in place, to try other settings.
  if (!process.env.KEEP_WORK) fs.rmSync(WORK, { recursive: true, force: true });
  else console.log("kept " + WORK);
  console.log("wrote " + OUT);
})().catch((e) => { console.error(e); process.exit(1); });
