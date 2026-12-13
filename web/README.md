# Crawler web UI

Vite + React 18 + TypeScript frontend for the crawler API.

- `npm install` then `npm run dev` - dev server on http://localhost:3000, `/api` proxied to http://localhost:8080
- `npm run build` - type-check and build to `dist/`
- `npm run lint` - oxlint
- `Dockerfile` - builds the app and serves it with nginx on port 80; `/api/` is proxied to `http://api:8080`

Screens: `/` Start Crawl, `/jobs/:jobId` Job Details (live progress + page tree), `/history` History.
