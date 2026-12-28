FROM node:22-bookworm-slim AS base
WORKDIR /app

FROM base AS build
COPY package.json package-lock.json tsconfig.json ./
ENV PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY src ./src
RUN npm run build -- --sourceMap false \
    && npm prune --omit=dev --offline --ignore-scripts --no-audit --no-fund
COPY config ./config
RUN gzip -9n config/game-quest-index.json

FROM base
COPY --from=build /app/package.json ./package.json
COPY --from=build /app/node_modules ./node_modules
# Both discovery and detail parsing launch headless Chromium. Use the browser
# revision from the locked Playwright package, including on linux/arm64.
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates tesseract-ocr tesseract-ocr-chi-sim tesseract-ocr-eng \
    && node node_modules/playwright/cli.js install --with-deps --only-shell chromium \
    && chmod -R a+rX /ms-playwright \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/dist ./dist
COPY --from=build /app/config ./config
ENV NODE_ENV=production
ENV OMP_THREAD_LIMIT=1
ENTRYPOINT ["node", "dist/index.js"]
