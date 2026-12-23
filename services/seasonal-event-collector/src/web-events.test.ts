import assert from "node:assert/strict";
import test from "node:test";
import { collectWebEvents, parseWebEvent } from "./web-events.js";
import { discoverFromSdoNewsApi } from "./discovery.js";
import { validateDocument } from "./validate.js";

const notice = { id: 396749, title: "性能测试软件截图活动现已开启！", publishedAt: "2026-12-18T08:54:19.000Z" };
const text = "活动时间：即日起至2027年1月11日22:59";
const event = parseWebEvent(notice, text)!;
const now = new Date("2026-12-23T08:00:00Z");

test("website notices never enter game project discovery, even with a seasonal title", async () => {
  const result = await discoverFromSdoNewsApi("https://cqnews.web.sdo.com/api/news/newsList?gameCode=ff",
    {}, undefined, async url => {
      assert.ok(url.includes("newsList"));
      return { Code: "0", Data: [{ Id: notice.id, Title: "星芒节截图活动", PublishDate: "2026/12/18 16:54:19" }] };
    });
  assert.equal(result.webAnnouncements.length, 1);
  assert.deepEqual(result.links, []);
  assert.deepEqual(result.errors, []);
});

test("immediate announcements, midnight, precise boundaries and maintenance conditions", () => {
  assert.equal(event.startAt, notice.publishedAt);
  assert.equal(event.endAt, "2027-01-11T23:00:00+08:00");
  assert.equal(event.sourceUrl, "https://ff.web.sdo.com/web8/index.html#/newstab/newscont/396749");
  assert.equal(parseWebEvent(notice, "正式上架！折扣时间：上架后至2026年12月31日24点")?.endAt, "2027-01-01T00:00:00+08:00");
  assert.equal(parseWebEvent(notice, "活动时间：2026年7月25日18:00-2027年3月1日14:00")?.endAt, "2027-03-01T14:00:00+08:00");
  const pending = parseWebEvent(notice, "上架时间：2026年11月16日16:00 ～ 8.0版本更新维护开始前");
  assert.equal(pending?.endCondition, "8.0版本更新维护开始前");
  assert.equal(pending?.endAt, undefined);
  for (const invalid of ["优惠券使用期限：即日起~2026/12/31 24:00", "折扣时间：上架后至2026年12月31日24点",
    "活动时间：即日起至2027年2月29日15:00", "活动时间：另行公布"]) assert.equal(parseWebEvent(notice, invalid), undefined);
});

test("only minimal official links are legal and only in v2", () => {
  const doc = { schemaVersion: 2 as const, dataVersion: 1, publishedAt: now.toISOString(), events: [], webEvents: [event] };
  validateDocument(doc);
  assert.throws(() => validateDocument({ ...doc, schemaVersion: 1 }));
  assert.throws(() => validateDocument({ ...doc, webEvents: [event, event] }));
  for (const patch of [{ rewards: [] }, { location: null }, { sourceUrl: "https://example.org/" },
    { endCondition: "待定" }, { endAt: event.startAt }, { endAt: undefined }]) {
    assert.throws(() => validateDocument({ ...doc, webEvents: [{ ...event, ...patch }] }));
  }
});

test("recheck retained links, expose failures and retire expired entries", async () => {
  const failed = await collectWebEvents([], [event], now, { attempts: 1 }, async () => new Response(null, { status: 503 }));
  assert.deepEqual(failed.events, [event]);
  assert.equal(failed.failures.length, 1);
  const refreshed = await collectWebEvents([], [event], now, { attempts: 1 }, async () =>
    Response.json({ Code: "0", Data: { Title: notice.title, Content: text.replace("11日", "12日") } }));
  assert.equal(refreshed.events[0].endAt, "2027-01-12T23:00:00+08:00");
  const expired = await collectWebEvents([], [event], new Date(event.endAt!), { attempts: 1 }, async () => assert.fail());
  assert.deepEqual(expired, { events: [], failures: [] });
});

test("stop optional checks when the official API returns HTML and retain unexpired links", async () => {
  let requests = 0;
  const entries = [1, 2, notice.id].map(id => ({ ...notice, id }));
  const result = await collectWebEvents(entries, [event], now, {}, async () => {
    requests++;
    return new Response("<html></html>");
  });
  assert.equal(requests, 2);
  assert.equal(result.failures.length, 3);
  assert.deepEqual(result.events, [event]);
});
