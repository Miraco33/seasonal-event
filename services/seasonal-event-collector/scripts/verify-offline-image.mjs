import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { chromium } from "playwright";
import { loadCollectorConfiguration } from "../dist/configuration.js";
import { recognizeImage, imageCoordinates } from "../dist/image-ocr.js";
import { readTaskImages } from "../dist/task-images.js";
import { parseDetailPage } from "../dist/source.js";

// Run in a network-disabled container. Only the HTTP responses are fixtures.
// Supply the previously saved FF15 task image, never the live publisher's .env.
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
const bytes = readFileSync(process.argv[2]);
assert.equal(sha(bytes), "5ca4805de07be317f9e34744548695c318a20e0f369623979395a6cb841482fe");
const index = loadCollectorConfiguration().overrides.gameIndex;
const url = "https://actff1.web.sdo.com/project/20260915ffxv/index.html";
const map = "https://static.web.sdo.com/jijiamobile/pic/ff14/20190715FFXV/f0XNIWR0djaC75nnTnghqNy16s.png";
const html = `<!doctype html><html lang="zh-CN"><meta charset="utf-8">
  <title>最终幻想XIV x 最终幻想XV 「献给英雄的夜曲」 | 《最终幻想14》官方网站</title>
  <p>2026年9月24日16:00 ～ 2026年10月13日22:59</p>
  <div class="quest"><h3>黑衣青年</h3><p>在乌尔达哈现世回廊出现的琪琵·嘉奇亚，似乎有什么话想对冒险者说。</p>
  <p>任意职业 50级</p></div><div class="map"><img width="640" height="640" src="${map}"></div>
  <div class="rewards"><img alt="雷迦利亚G型认证密钥"></div></html>`;
const browser = await chromium.launch({ headless: true, executablePath: process.env.PLAYWRIGHT_EXECUTABLE_PATH });
try {
  const page = await browser.newPage({ locale: "zh-CN", timezoneId: "Asia/Shanghai" });
  await page.route("**/*", route => {
    const target = route.request().url();
    if (target === url) return route.fulfill({ contentType: "text/html; charset=utf-8", body: html });
    if (target === map) return route.fulfill({ contentType: "image/png", body: bytes });
    return route.abort();
  });
  const sample = await page.evaluate(() => {
    const canvas = document.createElement("canvas");
    canvas.width = 700; canvas.height = 180;
    const ctx = canvas.getContext("2d");
    ctx.fillStyle = "white"; ctx.fillRect(0, 0, 700, 180);
    ctx.fillStyle = "black"; ctx.font = "52px sans-serif";
    ctx.fillText("季节活动 任务地图", 30, 66);
    ctx.fillText("SEASONAL EVENT 2026", 30, 145);
    return canvas.toDataURL().split(",")[1];
  });
  const ocr = await recognizeImage(Buffer.from(sample, "base64"));
  const text = ocr.lines.map(line => line.text).join(" ").replace(/\s+/g, "");
  assert.match(text, /季节活动|任务地图/);
  assert.match(text, /SEASONALEVENT2026/i);
  const issues = [];
  let coordinates;
  const event = await parseDetailPage(page, url, {
    attempts: 1, eventIds: { [url]: "offline-ff15" }, allowPartial: true,
    overrides: { gameIndex: index, verifiedQuests: [], locations: {}, rewards: {}, completion: {} },
    onEnrichmentIssue: (_, code) => issues.push(code),
    imageEvidenceReader: async (p, name) => {
      // Playwright's APIRequestContext is separate from page.route.
      const evidence = await readTaskImages({
        locator: p.locator.bind(p), evaluate: p.evaluate.bind(p),
        context: () => ({ request: { get: async target => {
          assert.equal(target, map);
          return { ok: () => true, url: () => map, headers: () => ({ "content-type": "image/png" }),
            body: async () => bytes, dispose: async () => {} };
        } } }),
      }, name);
      coordinates = imageCoordinates(evidence.lines);
      return evidence;
    },
  });
  assert.deepEqual(issues, []);
  assert.deepEqual(coordinates.map(c => [c.x, c.y]), [[8.5, 9.7]]);
  assert.deepEqual([event.questName, event.questNpc, event.location?.mapId, event.questId, event.achievementId],
    ["黑衣青年", "琪琵·嘉奇亚", 13, 68696, 2241]);
  assert.equal(event.startAt, "2026-09-24T16:00:00+08:00");
  assert.equal(event.endAt, "2026-10-13T23:00:00+08:00");
  assert.ok(event.rewards.some(item => item.name === "雷迦利亚G型认证密钥"));
  const { lastVerifiedAt, ...stableEvent } = event;
  console.log(JSON.stringify({ arch: process.arch, node: process.version, browser: browser.version(),
    quests: index.quests.length, achievements: index.achievements.length, indexHash: sha(JSON.stringify(index)),
    eventHash: sha(JSON.stringify(stableEvent)), fontOcr: text.slice(0, 64), coordinates, issues }));
} finally { await browser.close(); }
