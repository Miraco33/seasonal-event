import type { Page } from "playwright";
import { rasterDimensions } from "./image-ocr.js";

const maxPixels = 8_000_000;

export async function prepareCoordinateImages(page: Page, bytes: Buffer): Promise<{
  line: Buffer; x: Buffer; y: Buffer;
} | undefined> {
  if (bytes.length === 0 || bytes.length > 10 * 1024 * 1024) {
    throw new Error("coordinate image exceeds the 10 MiB bound");
  }
  const dimensions = rasterDimensions(bytes);
  if (!dimensions || dimensions.width * dimensions.height > maxPixels) {
    throw new Error("coordinate image has invalid dimensions or exceeds 8 megapixels");
  }
  const mime = bytes[0] === 137 ? "image/png" : "image/jpeg";
  const prepared = await page.evaluate(async ({ source, expected, limit }) => {
    const image = new Image();
    image.src = source;
    await image.decode();
    const width = image.naturalWidth;
    const height = image.naturalHeight;
    if (width !== expected.width || height !== expected.height || width * height > limit) {
      throw new Error("decoded coordinate image dimensions do not match its bounded header");
    }
    function canvas(width: number, height: number): HTMLCanvasElement {
      if (width <= 0 || height <= 0 || width * height > limit) {
        throw new Error("derived coordinate image exceeds 8 megapixels");
      }
      const result = document.createElement("canvas");
      result.width = width;
      result.height = height;
      return result;
    }
    function context(element: HTMLCanvasElement): CanvasRenderingContext2D {
      const result = element.getContext("2d");
      if (!result) throw new Error("coordinate image canvas is unavailable");
      result.fillStyle = "#fff";
      result.fillRect(0, 0, element.width, element.height);
      return result;
    }
    const original = canvas(width, height);
    const originalContext = context(original);
    originalContext.drawImage(image, 0, 0);
    // Label connected white strokes across the entire image. Decorative red
    // areas and the position of the map within the poster are irrelevant.
    const data = originalContext.getImageData(0, 0, width, height).data;
    // Zero is background, -1 is unvisited ink, positive IDs identify a stroke.
    const labels = new Int32Array(width * height);
    for (let i = 0; i < labels.length; i++) {
      const offset = i * 4;
      if (data[offset] > 200 && data[offset + 1] > 200 && data[offset + 2] > 200) labels[i] = -1;
    }
    type Glyph = { id: number; left: number; right: number; top: number; bottom: number; axis?: "X" | "Y" };
    const glyphs: Glyph[] = [];
    const queue = new Int32Array(labels.length);
    for (let i = 0; i < labels.length; i++) {
      if (labels[i] !== -1) continue;
      const id = i + 1;
      let left = width, right = 0, top = height, bottom = 0, count = 0;
      const visit = (index: number) => {
        if (labels[index] !== -1) return;
        labels[index] = id;
        queue[count++] = index;
      };
      visit(i);
      for (let head = 0; head < count; head++) {
        const index = queue[head], x = index % width, y = Math.floor(index / width);
        left = Math.min(left, x); right = Math.max(right, x);
        top = Math.min(top, y); bottom = Math.max(bottom, y);
        if (x > 0) visit(index - 1);
        if (x + 1 < width) visit(index + 1);
        if (y > 0) visit(index - width);
        if (y + 1 < height) visit(index + width);
      }
      const w = right - left + 1, h = bottom - top + 1;
      if (h < 3 || w < 2 || w > h * 1.5 || count < w * h * 0.3) continue;
      const glyph: Glyph = { id, left, right, top, bottom };
      // Both letters have two arms narrowing to the middle. X opens up
      // again below the crossing, while Y ends in a single central stem.
      if (h >= 10 && w >= h * 0.5 && w <= h * 1.2) {
        const span = (fraction: number) => {
          const row = (top + Math.round((h - 1) * fraction)) * width;
          let first = left, last = right;
          while (first <= right && labels[row + first] !== id) first++;
          while (last >= left && labels[row + last] !== id) last--;
          return (last - first + 1) / w;
        };
        if (span(0.12) >= 0.7 && span(0.5) <= 0.6) {
          const foot = span(0.88);
          if (foot >= 0.7) glyph.axis = "X";
          else if (foot <= 0.5) glyph.axis = "Y";
        }
      }
      glyphs.push(glyph);
      if (glyphs.length > 4096) return undefined; // Bound pair searches on noisy images.
    }

    // Require the two dots of a colon immediately after each letter. This
    // also rejects digits with a narrow waist (such as 8) as false anchors.
    const anchors = glyphs.filter(g => {
      if (!g.axis) return false;
      const h = g.bottom - g.top + 1;
      const dots = glyphs.filter(dot => dot.left > g.right && dot.right <= g.right + h * 0.7 &&
        dot.top >= g.top && dot.bottom <= g.bottom + h * 0.1 &&
        dot.bottom - dot.top + 1 >= h * 0.18 && dot.bottom - dot.top + 1 < h * 0.45 &&
        dot.right - dot.left + 1 >= h * 0.18);
      return dots.some(upper => dots.some(lower => Math.abs(upper.left - lower.left) < h * 0.12 &&
        lower.top - upper.top > h * 0.3 && lower.top - upper.top < h * 0.7));
    });
    // Match labels by baseline and size before cropping. Never combine axes
    // from different rows or choose arbitrarily between multiple pairs.
    const ys = anchors.filter(g => g.axis === "Y");
    let pair: { x: Glyph; y: Glyph } | undefined;
    for (const x of anchors) {
      if (x.axis !== "X") continue;
      const h = x.bottom - x.top + 1;
      for (const y of ys) {
        if (y.left - x.left < 2 * h || y.left - x.left > 7 * h ||
            Math.abs(y.top - x.top) > h * 0.1 || Math.abs(y.bottom - x.bottom) > h * 0.1) continue;
        if (pair) return undefined;
        pair = { x, y };
      }
    }
    if (!pair) return undefined;
    const { x, y } = pair;
    const h = x.bottom - x.top + 1;
    // Retain digits on the baseline and small punctuation, excluding the
    // background bleeding into the spaces between them.
    const row = glyphs.filter(g => g.left >= x.left && g.right < y.left + h * 5 &&
      g.right - g.left + 1 >= h * 0.18 && g.bottom - g.top + 1 >= h * 0.18 &&
      g.top >= x.top - h * 0.1 && g.bottom <= x.bottom + h * 0.1 &&
      (g.bottom >= x.bottom - h * 0.1 || g.bottom - g.top + 1 < h * 0.45));
    const digits = row.filter(g => g.bottom - g.top + 1 >= h * 0.5);
    if (!digits.some(g => g.left > x.right && g.right < y.left) || !digits.some(g => g.left > y.right)) return undefined;
    const xRight = Math.max(...row.filter(g => g.right < y.left).map(g => g.right));
    const right = Math.max(...row.map(g => g.right));
    const top = Math.min(...row.map(g => g.top)), bottom = Math.max(...row.map(g => g.bottom));
    const keep = new Set(row.map(g => g.id));
    const text = canvas(right - x.left + 1, bottom - top + 1);
    const textContext = context(text);
    const pixels = textContext.getImageData(0, 0, text.width, text.height);
    for (let j = 0; j < text.height; j++) {
      for (let i = 0; i < text.width; i++) {
        if (!keep.has(labels[(j + top) * width + i + x.left])) continue;
        const offset = (j * text.width + i) * 4;
        pixels.data[offset] = pixels.data[offset + 1] = pixels.data[offset + 2] = 0;
      }
    }
    textContext.putImageData(pixels, 0, 0);
    const crop = (start: number, end: number): string => {
      const padding = 16;
      const result = canvas((end - start) * 2 + padding * 2, text.height * 2 + padding * 2);
      const ctx = context(result);
      ctx.imageSmoothingEnabled = false;
      ctx.drawImage(text, start - x.left, 0, end - start, text.height,
        padding, padding, (end - start) * 2, text.height * 2);
      return result.toDataURL("image/png");
    };
    return { line: crop(x.left, right + 1), x: crop(x.left, xRight + 1), y: crop(y.left, right + 1) };
  }, { source: "data:" + mime + ";base64," + bytes.toString("base64"), expected: dimensions, limit: maxPixels });
  if (!prepared) return undefined;
  return {
    line: Buffer.from(prepared.line.split(",")[1], "base64"),
    x: Buffer.from(prepared.x.split(",")[1], "base64"),
    y: Buffer.from(prepared.y.split(",")[1], "base64"),
  };
}
