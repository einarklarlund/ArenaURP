# WebRTC Cross-Browser Join Smoke Test

Reproduces **Firefox ↔ Chromium** WebGL joins locally (or against live GitHub Pages) without needing a second person.

## One-time setup

```bash
cd Tools/WebRTCTest
npm install
npx playwright install chromium firefox
```

## Run locally against `ArenaInfra` + `builds/webgl`

1. Start the local backend stack in `ArenaInfra`:
   ```bash
   cd ../ArenaInfra
   ./infra/local-stack.sh
   ```
2. Build WebGL (`./deploy_local.sh` or Unity's `Build > Build WebGL Development`) so `builds/webgl/index.html` exists.
3. Run the smoke test:
   ```bash
   cd Tools/WebRTCTest
   # Default: Firefox hosts, Chromium joins
   npm test

   # Both directions (Firefox->Chromium and Chromium->Firefox)
   npm run test:both

   # Force off-LAN STUN (srflx) path by dropping host/.local candidates
   npm run test:srflx
   ```

## Run against live GitHub Pages (no local build needed)

```bash
node join-smoke.mjs --url https://einarklarlund.github.io/ArenaURP/ --both --filter-local
```

On any failure (or with `--dump`), both peers' console logs and `window.__lastWebRTCDiag` snapshots are saved to `Tools/WebRTCTest/artifacts/`.
