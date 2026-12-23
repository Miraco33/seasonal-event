import { setTimeout as delay } from "node:timers/promises";
import { readAnnouncement, type SourceFailure } from "./collection.js";
import type { WebAnnouncement } from "./discovery.js";
import type { WebEvent } from "./models.js";
import type { NetworkOptions } from "./network.js";
import { parseConditionalTimeWindow, parseTimeWindow } from "./source.js";

// Only the labeled campaign window is authoritative. In particular a coupon,
// prize claim or shipping deadline must never stand in for the event window.
export function parseWebEvent(entry: WebAnnouncement, text: string): WebEvent | undefined {
  const label = /(?:活动时间|贩售时间|销售时间|上架时间|折扣时间|投稿时间|征集时间|促销时间)\s*[:：]\s*([^\n。；]{1,120})/g;
  for (const match of text.matchAll(label)) {
    const value = match[1].trim();
    let window = /^\d{4}/.test(value) ? parseTimeWindow(value) ?? parseConditionalTimeWindow(value) : null;
    const immediate = value.match(/^(?:即日起|上架后|即刻起)\s*[~～至—–-]+\s*(.+)$/);
    if (immediate && (!value.startsWith("上架后") || /正式上架|现已上架|已开售/.test(text))) {
      // Use the announcement timestamp as the earliest confirmed availability.
      const local = new Date(Date.parse(entry.publishedAt) + 8 * 3600000).toISOString();
      const start = local.slice(0, 16).replace("T", " ");
      const end = immediate[1].replace(/24\s*(?:点|[:：]00)(?!\d)/, "23:59");
      const range = parseTimeWindow(start + " ～ " + end);
      if (range && Date.parse(range.endAt) > Date.parse(entry.publishedAt))
        window = { ...range, startAt: entry.publishedAt };
    }
    if (!window) continue;
    return { id: "web-" + entry.id, title: entry.title, ...window,
      sourceUrl: "https://ff.web.sdo.com/web8/index.html#/newstab/newscont/" + entry.id };
  }
  return undefined;
}

export async function collectWebEvents(entries: WebAnnouncement[], previous: WebEvent[], now: Date,
  options: NetworkOptions, fetchImpl = globalThis.fetch): Promise<{ events: WebEvent[]; failures: SourceFailure[] }> {
  const failures: SourceFailure[] = [];
  const byId = new Map(entries.map(entry => [entry.id, entry]));
  const retained = new Map<string, WebEvent>();
  for (const event of previous) {
    if (event.endAt && Date.parse(event.endAt) <= now.getTime()) continue;
    const id = Number(event.id.slice(4));
    // Recheck long-running campaigns even after they leave the discovery window.
    if (!byId.has(id) && event.endAt) byId.set(id, { id, title: event.title, publishedAt: event.startAt });
    retained.set(event.id, event);
  }
  const result = new Map<string, WebEvent>();
  let consecutiveFailures = 0;
  let stopRequests = false;
  for (const entry of byId.values()) {
    const url = "https://cqnews.web.sdo.com/api/news/newsDetail?gameCode=ff&id=" + entry.id;
    const old = retained.get("web-" + entry.id);
    let event: WebEvent | undefined;
    try {
      if (stopRequests) throw new Error("website notice checks suspended after repeated source failures");
      // Keep optional notices sequential and paced. Leave retries to the next
      // scheduled refresh if the news service is rejecting requests.
      if (fetchImpl === globalThis.fetch) await delay(1000);
      const detail = await readAnnouncement(url, fetchImpl, { ...options, attempts: 1 });
      consecutiveFailures = 0;
      event = parseWebEvent({ ...entry, title: detail.title.trim() || entry.title }, detail.text);
      if (!event && old) throw new Error("previous website campaign window no longer verifiable");
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      if (++consecutiveFailures >= 2 || /HTTP (?:403|429) /.test(message)) stopRequests = true;
      failures.push({ url, message });
      event = old;
    }
    if (!event || (event.endAt && Date.parse(event.endAt) <= now.getTime())) continue;
    // An extension notice replaces the original campaign, not a second activity.
    const key = /月卡启航计划/.test(event.title) ? "月卡启航计划:" + Date.parse(event.startAt) : event.id;
    if (!result.has(key) || entry.id > Number(result.get(key)!.id.slice(4))) result.set(key, event);
  }
  return { events: [...result.values()].sort((a, b) => a.id.localeCompare(b.id)), failures };
}
