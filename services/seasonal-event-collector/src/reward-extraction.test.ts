import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import test, { after, before } from "node:test";
import { chromium, type Browser, type Page } from "playwright";
import { extractRewards } from "./source.js";

let browser: Browser;
before(async () => {
  const executablePath = process.env.PLAYWRIGHT_EXECUTABLE_PATH?.trim() || (process.platform === "win32" ? [
    "C:/Program Files/Google/Chrome/Application/chrome.exe", "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  ].find(existsSync) : undefined);
  browser = await chromium.launch({ headless: true, ...(executablePath ? { executablePath } : {}) });
});
after(async () => { await browser?.close(); });

async function fixture(html: string): Promise<Page> {
  const page = await browser.newPage();
  await page.route("https://static.web.sdo.com/**", route => route.abort());
  await page.setContent(html, { waitUntil: "domcontentloaded" });
  return page;
}

type Item = { name: string; category: string; icon: string; flags: string[] };
const items: Item[] = [
  { name: "狰狞熊头套", category: "头部防具", icon: "head.png", flags: ["珍稀", "独占"] },
  { name: "狂笑守夜菇", category: "家具", icon: "mushroom.png", flags: ["独占"] },
];

// Reduced official reward/tooltip structure. The delayed mouse handler models
// the site's existing script; the extractor must discover the supplied names.
function itemFixture(values: Item[], hydrate = true, initialTooltip = ""): string {
  return `<style>
    .js__db_tooltip { position:relative; display:inline-block; width:76px; height:76px; }
    .db_popup { position:absolute; inset:0; }
    .db-tooltip__wrapper { position:absolute; left:400px; top:100px; width:0; height:0; }
    .panel { width:300px; }
  </style><div class="content__event-reward"><h3>活动奖励</h3>
    <h4><img alt="防具"></h4><ul class="content__item__list">
    ${values.map((item, index) => `<li class="js__db_tooltip">
      <img alt="" class="db-tooltip__item__icon__item_image" width="64" height="64" src="https://static.web.sdo.com/${item.icon}">
      <div class="db_popup" data-ldst-href="/lodestone/playguide/db/item/${index + 1}/"></div></li>`).join("")}
    </ul></div>${initialTooltip}${hydrate ? `<script>
      const items = ${JSON.stringify(values)};
      document.querySelectorAll('.js__db_tooltip').forEach((element, index) => {
        element.addEventListener('mouseenter', () => setTimeout(() => {
          let tooltip = document.querySelector('.db-tooltip__wrapper');
          if (!tooltip) { tooltip = document.createElement('div'); document.body.append(tooltip); }
          tooltip.className = 'db-tooltip db-tooltip__wrapper item_detail_box'; tooltip.style.display = 'block';
          const item = items[index];
          tooltip.innerHTML = '<div class="panel"><img class="db-tooltip__item__icon__item_image" src="https://static.web.sdo.com/' + item.icon + '">' +
            item.flags.map(flag => '<span class="' + (flag === '珍稀' ? 'rare' : 'ex_bind') + '">' + flag + '</span>').join('') +
            '<h2 class="db-tooltip__item__name">' + item.name + '</h2><p class="db-tooltip__item__category">' + item.category +
            '</p><p>不可出售不可在市场出售</p></div>';
        }, 60));
      });
    </script>` : ""}`;
}

test("unnamed reward icons hydrate Chinese item names, categories and flags after hover", { timeout: 15000 }, async () => {
  const page = await fixture(itemFixture(items));
  try {
    const rewards = await extractRewards(page);
    assert.deepEqual(rewards.map(({ name, category }) => ({ name, category })), items.map(({ name, category }) => ({ name, category })));
    assert.deepEqual(rewards[0].flags, ["珍稀", "独占", "不可出售", "不可在市场出售"]);
    assert.ok(rewards[1].description.includes("狂笑守夜菇"));
    assert.ok(rewards.every(reward => !reward.description.includes(reward.name === items[0].name ? items[1].name : items[0].name)));
  } finally { await page.close(); }
});

test("items sharing an icon wait for their own delayed tooltip instead of reusing the previous name", { timeout: 15000 }, async () => {
  const page = await fixture(itemFixture(items.map(item => ({ ...item, icon: "shared.png" }))));
  try {
    assert.deepEqual((await extractRewards(page)).map(reward => reward.name), items.map(item => item.name));
  } finally { await page.close(); }
});

test("stale tooltips from another item cannot fill an unnamed reward", { timeout: 15000 }, async () => {
  const stale = `<div class="db-tooltip__wrapper item_detail_box"><div class="panel">
    <img class="db-tooltip__item__icon__item_image" src="https://static.web.sdo.com/other.png">
    <h2 class="db-tooltip__item__name">别处的物品</h2></div></div>`;
  const page = await fixture(itemFixture([items[0]], false, stale));
  try { assert.deepEqual(await extractRewards(page), []); } finally { await page.close(); }
});

test("a stale tooltip using the same icon still needs a fresh item name", { timeout: 15000 }, async () => {
  const stale = `<div class="db-tooltip__wrapper item_detail_box"><div class="panel">
    <img class="db-tooltip__item__icon__item_image" src="https://static.web.sdo.com/head.png">
    <h2 class="db-tooltip__item__name">先前的物品</h2></div></div>`;
  const page = await fixture(itemFixture([items[0]], false, stale));
  try { assert.deepEqual(await extractRewards(page), []); } finally { await page.close(); }
});

// Some seasonal pages use separate artwork for the list and the item card.
// Replay the site's per-item response, including its binding to data-ldst-href.
function keyedFixture(key: string, renderedName = "转梦兽"): string {
  return `<div class="content__item__list"><div class="js__db_tooltip">
    <img alt="" class="db-tooltip__item__icon__item_image" src="https://static.web.sdo.com/event/images/list.png">
    <div style="height:64px;width:64px" data-ldst-href="/lodestone/playguide/db/item/${key}/"></div>
  </div></div><script>
    const eorzeadb = { pushup(data) {
      document.body.insertAdjacentHTML("beforeend", data.html.replace("转梦兽", "${renderedName}"));
    }};
    document.querySelector(".js__db_tooltip").addEventListener("mouseenter", () => {
      const script = document.createElement("script");
      script.src = "https://static.web.sdo.com/event/item/${key}.js";
      document.head.append(script);
    });
  </script>`;
}

for (const [label, responseKey, renderedName, accepted] of [
  ["matching item key and rendered card", "ab123", "转梦兽", true],
  ["wrong response key", "ab124", "转梦兽", false],
  ["unrelated rendered card", "ab123", "先前的物品", false],
] as const) {
  test(`different list and tooltip icons: ${label}`, { timeout: 15000 }, async () => {
    const page = await fixture(keyedFixture("ab123", renderedName));
    const html = `<div class="db-tooltip__wrapper"><img class="db-tooltip__item__icon__item_image"
      src="https://static.web.sdo.com/event/images/card.png"><span class="rare">珍稀</span>
      <h2 class="db-tooltip__item__name">转梦兽</h2><p class="db-tooltip__item__category">宠物</p></div>`;
    await page.route("https://static.web.sdo.com/event/item/*.js", route => route.fulfill({
      contentType: "application/javascript", body: `eorzeadb.pushup(${JSON.stringify({ path: "item", key: responseKey, html })});`,
    }));
    try {
      const rewards = await extractRewards(page);
      assert.deepEqual(rewards.map(r => [r.name, r.category, r.flags]), accepted ? [["转梦兽", "宠物", ["珍稀"]]] : []);
    } finally { await page.close(); }
  });
}

test("hidden item metadata and category artwork keep missing reward names unknown", { timeout: 15000 }, async () => {
  const hidden = `<div class="db-tooltip__wrapper item_detail_box" style="display:none"><div class="panel">
    <img class="db-tooltip__item__icon__item_image" src="https://static.web.sdo.com/head.png">
    <h2 class="db-tooltip__item__name">隐藏的旧物品</h2></div></div>`;
  const page = await fixture(itemFixture([items[0]], false, hidden));
  try { assert.deepEqual(await extractRewards(page), []); } finally { await page.close(); }
});

test("named image rewards and exchange tables retain their existing extraction behavior", { timeout: 15000 }, async () => {
  const page = await fixture(`<div class="rewards"><h4><img alt="坐骑"></h4>
    <img alt="粉红糖豆人" width="64" height="64"><img alt="" width="64" height="64"></div>
    <table><thead><tr><th>可交换道具</th><th>所需数量</th></tr></thead>
    <tbody><tr><td>粉红糖豆人</td><td>350</td></tr><tr><td>糖豆企鹅</td><td>350</td></tr></tbody></table>
    <table><thead><tr><th>新闻导航</th></tr></thead><tbody><tr><td>官网首页</td></tr></tbody></table>`);
  try { assert.deepEqual((await extractRewards(page)).map(reward => reward.name), ["粉红糖豆人", "糖豆企鹅"]); }
  finally { await page.close(); }
});

test("FFXVI item lists read rendered names and categories only from the event items", { timeout: 15000 }, async () => {
  const item = (name: string, category: string) => `<li><div class="ffxvi__items__name">
    <h4 class="event-item__list__name">${name}</h4><div class="event-item__list__equipment"><p>${category}</p></div>
    </div></li>`;
  const page = await fixture(`<div class="ffxvi__items__list">${item("无关物品", "其他")}</div>
    <div class="ffxvi__items" id="event-items">
      <div class="ffxvi__items__list" id="pic1">${item("美堤亚上衣", "身体防具")}</div>
      <div class="ffxvi__items__list" id="pic2">${item("托加尔魔笛", "其他")}</div>
      <div class="ffxvi__items__list" id="pic3">${item("小托加尔", "宠物")}</div>
      <ul class="ffxvi__items__list" id="pic4">${item("九宫幻卡：克莱夫·罗斯菲尔德", "九宫幻卡")}</ul>
    </div>`);
  try {
    const rewards = await extractRewards(page);
    assert.deepEqual(rewards.map(({ name, category }) => [name, category]), [
      ["美堤亚上衣", "身体防具"], ["托加尔魔笛", "其他"], ["小托加尔", "宠物"],
      ["九宫幻卡：克莱夫·罗斯菲尔德", "九宫幻卡"],
    ]);
    assert.ok(rewards.every(({ description, flags }) => description === "" && flags.length === 0));
  } finally { await page.close(); }
});
