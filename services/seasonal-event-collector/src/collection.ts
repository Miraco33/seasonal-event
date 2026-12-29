import { createHash } from "node:crypto";
import type { CollectorConfiguration, EventMetadataOverride } from "./configuration.js";
import type { DiscoveryCandidate } from "./discovery.js";
import { candidateUrlKey, extractAnnouncementText } from "./discovery.js";
import type { EventsDocument, PendingSeasonalEvent, SeasonalEvent } from "./models.js";
import { retryOperation, type NetworkOptions } from "./network.js";
import { collectEvents, parseConditionalTimeWindow, parseTimeWindow, type ConditionalTimeWindow, type SourceOptions } from "./source.js";
import { validateDocument } from "./validate.js";

export interface SourceFailure { url: string; message: string }
export interface ReviewCandidate extends DiscoveryCandidate {
  stableEventId: string;
  reviewGaps: string[];
  knownStartAt?: string;
  officialEndCondition?: string;
}

export function stableEventId(url: string, configured: Record<string, string>): string {
  const key = sourceKey(url);
  const existing = Object.entries(configured).find(([source]) => sourceKey(source) === key);
  return existing?.[1] ?? `seasonal-${createHash("sha256").update(key).digest("hex").slice(0, 12)}`;
}

export async function collectAutomaticEvents(
  configuration: CollectorConfiguration,
  candidates: DiscoveryCandidate[],
  previous: EventsDocument | undefined,
  now: Date,
  networkOptions: NetworkOptions = {},
  dependencies: {
    collect?: (urls: string[], options: SourceOptions) => Promise<SeasonalEvent[]>;
    fetch?: typeof globalThis.fetch;
  } = {},
): Promise<{ events: SeasonalEvent[]; pendingEvents: PendingSeasonalEvent[]; failures: SourceFailure[]; enrichmentIssues: Array<SourceFailure & { code: string }>;
  reviewCandidates: ReviewCandidate[]; automaticSourceCount: number }> {
  const fetchImpl = dependencies.fetch ?? globalThis.fetch;
  const configuredIds = { ...configuration.eventIds };
  const sources = new Map<string, string>();
  const candidateByKey = new Map<string, DiscoveryCandidate>();
  const previousByKey = new Map<string, SeasonalEvent>();
  const previousPendingByKey = new Map<string, PendingSeasonalEvent>();
  const ignored = new Set(configuration.ignoredCandidateUrls.map(sourceKey));
  const allowedHosts = new Set(configuration.allowedCandidateHosts);
  const failures: SourceFailure[] = [];
  const enrichmentIssues: Array<SourceFailure & { code: string }> = [];
  const metadataFallbacks: Record<string, EventMetadataOverride> = {};
  const conditionalTimeFallbacks: Record<string, ConditionalTimeWindow> = {};
  const announcements = new Map<string, string>();

  for (const event of previous?.events ?? []) {
    previousByKey.set(sourceKey(event.sourceUrl), event);
    // Keep open/upcoming events under observation even when their announcement
    // leaves the news window. Expired automatic sources can leave the feed.
    if (Date.parse(event.endAt) > now.getTime() && !ignored.has(sourceKey(event.sourceUrl))) {
      sources.set(sourceKey(event.sourceUrl), event.sourceUrl);
      configuredIds[event.sourceUrl] = event.id;
      if (event.announcementUrl) announcements.set(sourceKey(event.sourceUrl), event.announcementUrl);
    }
  }
  for (const event of previous?.pendingEvents ?? []) {
    const key = sourceKey(event.sourceUrl);
    previousPendingByKey.set(key, event);
    if (!ignored.has(key)) {
      sources.set(key, event.sourceUrl);
      configuredIds[event.sourceUrl] = event.id;
      if (event.announcementUrl) announcements.set(key, event.announcementUrl);
    }
  }
  for (const url of configuration.approvedSourceUrls) sources.set(sourceKey(url), url);
  for (const candidate of candidates) {
    const key = sourceKey(candidate.url);
    const url = new URL(candidate.url);
    if (ignored.has(key) || url.protocol !== "https:" || !allowedHosts.has(url.hostname)) continue;
    const announcedWindow = candidate.announcementText ? parseTimeWindow(candidate.announcementText) : null;
    if (announcedWindow && Date.parse(announcedWindow.endAt) <= now.getTime() && !sources.has(key)) continue;
    sources.set(key, candidate.url);
    candidateByKey.set(key, candidate);
    if (candidate.announcementUrl) announcements.set(key, candidate.announcementUrl);
  }

  for (const [key, url] of sources) {
    const id = stableEventId(url, configuredIds);
    configuredIds[url] = id;
    const candidate = candidateByKey.get(key);
    let text = candidate?.announcementText;
    let headline = candidate?.title;
    const announcementUrl = announcements.get(key);
    // A saved candidate is not a fresh authoritative time check. Pending
    // deadlines must be re-read before extending their reminder freshness.
    if (announcementUrl && (!text || previousPendingByKey.has(key) || parseConditionalTimeWindow(text))) {
      try {
        const detail = await readAnnouncement(announcementUrl, fetchImpl, networkOptions);
        text = detail.text;
        headline = detail.title;
      } catch (error) {
        // A failed authoritative source is visible, and its last verified event
        // is retained below rather than replaced using a guessed time window.
        failures.push({ url: announcementUrl, message: message(error) });
        continue;
      }
    }
    const window = text ? parseTimeWindow(text) : null;
    const conditionalWindow = text ? parseConditionalTimeWindow(text) : null;
    if (conditionalWindow) conditionalTimeFallbacks[id] = conditionalWindow;
    metadataFallbacks[id] = {
      ...(headline?.trim() ? { title: headline.replace(/^【季节活动】\s*/, "").trim() } : {}),
      ...(window ?? {}),
    };
  }

  const announcementFailures = new Set(failures.map(failure => failure.url));
  const urls = [...sources].filter(([key]) => !announcementFailures.has(announcements.get(key) ?? "")).map(([, url]) => url);
  const collectedPending: PendingSeasonalEvent[] = [];
  const collected = urls.length === 0 ? [] : await (dependencies.collect ?? collectEvents)(urls, {
    ...networkOptions,
    eventIds: configuredIds,
    overrides: configuration.overrides,
    metadataFallbacks,
    conditionalTimeFallbacks,
    onPendingEvent: event => collectedPending.push(event),
    allowPartial: true,
    imageRecognitionAsOf: now.toISOString(),
    onSourceError: (url, error) => failures.push({ url, message: message(error) }),
    onEnrichmentIssue: (url, code, message) => enrichmentIssues.push({ url, code, message }),
  });
  const events = new Map<string, SeasonalEvent>();
  const pendingEvents = new Map<string, PendingSeasonalEvent>();
  const approved = new Set(configuration.approvedSourceUrls.map(sourceKey));
  for (const event of collected) {
    const key = sourceKey(event.sourceUrl);
    const withAnnouncement = { ...event, ...(announcements.has(key) ? { announcementUrl: announcements.get(key) } : {}) };
    try {
      validateDocument({ schemaVersion: 2, dataVersion: 1, publishedAt: now.toISOString(), events: [withAnnouncement] });
      if (Date.parse(event.endAt) > now.getTime() || approved.has(key)) events.set(key, withAnnouncement);
    } catch (error) { failures.push({ url: event.sourceUrl, message: message(error) }); }
  }
  for (const event of collectedPending) {
    const key = sourceKey(event.sourceUrl);
    const withAnnouncement = { ...event, ...(announcements.has(key) ? { announcementUrl: announcements.get(key) } : {}) };
    try {
      validateDocument({ schemaVersion: 2, dataVersion: 1, publishedAt: now.toISOString(), events: [],
        pendingEvents: [withAnnouncement], collectionStatus: { status: "alert", code: "candidate_review_required" } });
      if (events.has(key)) throw new Error(`activity appeared as both scheduled and pending: ${event.id}`);
      pendingEvents.set(key, withAnnouncement);
    } catch (error) { failures.push({ url: event.sourceUrl, message: message(error) }); }
  }
  for (const [key, url] of sources) {
    if (events.has(key) || pendingEvents.has(key)) continue;
    const old = previousByKey.get(key);
    const sourceFailed = failures.some(failure => sourceKey(failure.url) === key || failure.url === announcements.get(key));
    if (old && sourceFailed) events.set(key, old);
    const oldPending = previousPendingByKey.get(key);
    if (oldPending && sourceFailed) pendingEvents.set(key, oldPending);
  }
  const reviewCandidates: ReviewCandidate[] = [];
  for (const [key, candidate] of candidateByKey) {
    const failed = failures.find(failure => sourceKey(failure.url) === key || failure.url === announcements.get(key));
    if (failed) reviewCandidates.push({
      ...candidate,
      stableEventId: stableEventId(candidate.url, configuredIds),
      reviewGaps: ["required_title_or_time_not_verified"],
    });
  }
  // Missing rewards alone suppress the client's daily task. Surface that gap
  // even when the announcement, time window and quest map all parsed correctly.
  for (const [key, event] of events) {
    if (event.rewards.length || !event.questId || !event.achievementId || Date.parse(event.endAt) <= now.getTime() ||
        configuration.overrides.rewards[event.id] !== undefined) continue;
    const quest = configuration.overrides.gameIndex?.quests.find(row => row.id === event.questId);
    if (!quest?.festivalId || quest.isRepeatable || quest.journalGenreId < 238 || quest.journalGenreId > 249) continue;
    const old = previousByKey.get(key);
    if (old?.rewards.length && old.id === event.id && old.questId === event.questId && old.achievementId === event.achievementId &&
        old.startAt === event.startAt && old.endAt === event.endAt) {
      events.set(key, { ...event, rewards: old.rewards, lastVerifiedAt: old.lastVerifiedAt });
    }
    const existing = reviewCandidates.find(candidate => sourceKey(candidate.url) === key);
    if (existing) existing.reviewGaps.push("seasonal_rewards_not_verified");
    else reviewCandidates.push({
      ...(candidateByKey.get(key) ?? { url: event.sourceUrl, title: event.title, discoveredFrom: event.announcementUrl ?? event.sourceUrl,
        sourceType: "discovered" as const, matchedKeywords: [], reviewStatus: "pending" as const }),
      stableEventId: event.id, reviewGaps: ["seasonal_rewards_not_verified"],
    });
  }
  for (const [key, event] of pendingEvents) {
    if (reviewCandidates.some(candidate => sourceKey(candidate.url) === key)) continue;
    const candidate = candidateByKey.get(key) ?? { url: event.sourceUrl, title: event.title,
      discoveredFrom: event.announcementUrl ?? event.sourceUrl, sourceType: "discovered" as const,
      matchedKeywords: [], reviewStatus: "pending" as const };
    reviewCandidates.push({ ...candidate, stableEventId: event.id, reviewGaps: ["end_time_not_announced"],
      knownStartAt: event.startAt, officialEndCondition: event.endCondition });
  }
  const retainedEnrichmentIssues = enrichmentIssues.filter(issue => events.has(sourceKey(issue.url)) || pendingEvents.has(sourceKey(issue.url)));
  for (const issue of retainedEnrichmentIssues) {
    const key = sourceKey(issue.url);
    const existingReview = reviewCandidates.find(candidate => sourceKey(candidate.url) === key);
    if (existingReview) { if (!existingReview.reviewGaps.includes(issue.code)) existingReview.reviewGaps.push(issue.code); continue; }
    const candidate = candidateByKey.get(key);
    const event = events.get(key);
    reviewCandidates.push({ ...(candidate ?? { url: issue.url, title: event?.title ?? "Official task image", discoveredFrom: issue.url,
      sourceType: "discovered" as const, matchedKeywords: [], reviewStatus: "pending" as const }),
      stableEventId: stableEventId(issue.url, configuredIds), reviewGaps: [issue.code] });
  }
  return {
    events: [...events.values()].sort((a, b) => a.id.localeCompare(b.id)),
    pendingEvents: [...pendingEvents.values()].sort((a, b) => a.id.localeCompare(b.id)),
    failures,
    enrichmentIssues: retainedEnrichmentIssues,
    reviewCandidates,
    automaticSourceCount: [...sources.keys()].filter(key => !approved.has(key)).length,
  };
}

export function legacyEvents(document: EventsDocument): SeasonalEvent[] {
  return document.events.filter(event => {
    try { validateDocument({ ...document, schemaVersion: 1, webEvents: undefined, pendingEvents: undefined, events: [event], collectionStatus: undefined }); return true; }
    catch { return false; }
  }).map(({ announcementUrl: _announcementUrl, ...event }) => event);
}

function sourceKey(value: string): string {
  return candidateUrlKey(value);
}

export async function readAnnouncement(url: string, fetchImpl: typeof globalThis.fetch, options: NetworkOptions): Promise<{ title: string; text: string }> {
  const parsed = new URL(url);
  if (parsed.protocol !== "https:" || parsed.hostname !== "cqnews.web.sdo.com" ||
      parsed.pathname !== "/api/news/newsDetail" || parsed.searchParams.get("gameCode") !== "ff" ||
      !/^\d+$/.test(parsed.searchParams.get("id") ?? "")) throw new Error("untrusted announcement URL");
  return retryOperation(async () => {
    const response = await fetchImpl(url, { signal: AbortSignal.timeout(30000) });
    if (!response.ok) throw new Error(`HTTP ${response.status} while loading ${url}`);
    const value = await response.json() as { Code?: string; Data?: { Title?: string; Content?: string } };
    if (value.Code !== "0" || typeof value.Data?.Title !== "string" || typeof value.Data.Content !== "string") {
      throw new Error("official news detail returned an unsupported response");
    }
    return { title: value.Data.Title, text: extractAnnouncementText(value.Data) };
  }, { attempts: options.attempts ?? 3, baseDelayMs: options.baseDelayMs ?? 1000,
    onRetry: diagnostic => options.onRetry?.({ url, ...diagnostic }) });
}

function message(error: unknown): string { return error instanceof Error ? error.message : String(error); }
