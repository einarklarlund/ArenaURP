#!/usr/bin/env node
/**
 * Automated cross-browser (Firefox <-> Chromium) WebRTC join smoke test for ArenaURP.
 *
 * Drives a WebGL build using the URL query hooks (?autoHost=1, ?autoJoin=CODE,
 * ?filterLocal=1, ?signal=, ?telemetry=) and captures both peers' console logs and
 * window.__lastWebRTCDiag snapshots on failure.
 */

import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium, firefox } from 'playwright';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const DEFAULT_BUILD_DIR = path.resolve(__dirname, '..', '..', 'builds', 'webgl');
const ARTIFACTS_DIR = path.join(__dirname, 'artifacts');

function parseArgs(argv) {
    const opts = {
        url: null,
        buildDir: DEFAULT_BUILD_DIR,
        port: 8080,
        signal: null,
        telemetry: null,
        filterLocal: false,
        onlyRelay: false,
        reverse: false,
        both: false,
        headed: false,
        dump: false,
        timeoutSec: 45,
    };

    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (arg === '--url') opts.url = argv[++i];
        else if (arg === '--build-dir') opts.buildDir = path.resolve(argv[++i]);
        else if (arg === '--port') opts.port = parseInt(argv[++i], 10);
        else if (arg === '--signal') opts.signal = argv[++i];
        else if (arg === '--telemetry') opts.telemetry = argv[++i];
        else if (arg === '--filter-local') opts.filterLocal = true;
        else if (arg === '--only-relay') opts.onlyRelay = true;
        else if (arg === '--reverse') opts.reverse = true;
        else if (arg === '--both') opts.both = true;
        else if (arg === '--headed') opts.headed = true;
        else if (arg === '--dump') opts.dump = true;
        else if (arg === '--timeout') opts.timeoutSec = parseInt(argv[++i], 10);
        else if (arg === '--help' || arg === '-h') {
            console.log(`Usage: node join-smoke.mjs [options]
  --url <url>          Test an already-hosted build (e.g. https://einarklarlund.github.io/ArenaURP/)
  --build-dir <path>   Local WebGL build directory (default: ../../builds/webgl)
  --port <port>        Local static server port (default: 8080)
  --signal <wsUrl>     Override SignalAddress (?signal=...)
  --telemetry <url>    Override TelemetryUrl (?telemetry=...)
  --filter-local       Drop host/.local candidates (?filterLocal=1) to force STUN srflx path
  --only-relay         Force TURN relay only (?onlyRelay=1)
  --reverse            Chromium hosts, Firefox joins (default: Firefox hosts, Chromium joins)
  --both               Run both Firefox->Chromium and Chromium->Firefox
  --headed             Show browser windows
  --dump               Always save logs & diagnostic snapshots to artifacts/
  --timeout <sec>      Join timeout in seconds (default: 45)`);
            process.exit(0);
        }
    }
    return opts;
}

const MIME_TYPES = {
    '.html': 'text/html; charset=utf-8',
    '.js': 'application/javascript; charset=utf-8',
    '.wasm': 'application/wasm',
    '.data': 'application/octet-stream',
    '.json': 'application/json; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.png': 'image/png',
    '.ico': 'image/x-icon',
    '.svg': 'image/svg+xml',
};

function startStaticServer(buildDir, port) {
    if (!fs.existsSync(path.join(buildDir, 'index.html'))) {
        throw new Error(`No index.html found in ${buildDir}. Build WebGL first or pass --url.`);
    }

    const server = http.createServer((req, res) => {
        const reqUrl = new URL(req.url, `http://127.0.0.1:${port}`);
        let rel = decodeURIComponent(reqUrl.pathname);
        if (rel === '/') rel = '/index.html';
        const fullPath = path.resolve(buildDir, `.${rel}`);
        if (!fullPath.startsWith(buildDir) || !fs.existsSync(fullPath) || fs.statSync(fullPath).isDirectory()) {
            res.writeHead(404).end('Not Found');
            return;
        }

        const headers = { 'Cache-Control': 'no-store' };
        let baseName = fullPath;
        if (fullPath.endsWith('.br')) {
            headers['Content-Encoding'] = 'br';
            baseName = fullPath.slice(0, -3);
        } else if (fullPath.endsWith('.gz')) {
            headers['Content-Encoding'] = 'gzip';
            baseName = fullPath.slice(0, -3);
        }
        headers['Content-Type'] = MIME_TYPES[path.extname(baseName)] || 'application/octet-stream';

        res.writeHead(200, headers);
        fs.createReadStream(fullPath).pipe(res);
    });

    return new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(port, '127.0.0.1', () => resolve({
            url: `http://127.0.0.1:${port}/`,
            close: () => new Promise((r) => server.close(r)),
        }));
    });
}

function stripRichText(str) {
    return str.replace(/<[^>]+>/g, '');
}

function buildTestUrl(baseUrl, opts, extraParams) {
    const u = new URL(baseUrl);
    if (opts.signal) u.searchParams.set('signal', opts.signal);
    if (opts.telemetry) u.searchParams.set('telemetry', opts.telemetry);
    if (opts.filterLocal) u.searchParams.set('filterLocal', '1');
    if (opts.onlyRelay) u.searchParams.set('onlyRelay', '1');
    for (const [k, v] of Object.entries(extraParams)) {
        u.searchParams.set(k, v);
    }
    return u.toString();
}

function printDiagSummary(label, diag) {
    if (!diag) {
        console.log(`  [${label}] No window.__lastWebRTCDiag captured.`);
        return;
    }
    const pairs = diag.stats?.candidatePairs || [];
    const transport = diag.stats?.transports?.[0];
    console.log(`  [${label}] outcome=${diag.outcome} duration=${diag.durationMs}ms states=${JSON.stringify(diag.finalStates)} dtls=${transport?.dtlsState || 'n/a'}`);
    for (const p of pairs) {
        console.log(`    pair ${p.id}: state=${p.state} sent=${p.requestsSent} recvReq=${p.requestsReceived} recvResp=${p.responsesReceived} nominated=${p.nominated}`);
    }
}

async function runScenario(baseUrl, opts, { hostEngine, clientEngine, label }) {
    console.log(`\n=== Scenario: ${label} (filterLocal=${opts.filterLocal}, onlyRelay=${opts.onlyRelay}) ===`);
    const timeoutMs = opts.timeoutSec * 1000;

    const hostBrowser = await hostEngine.launch({ headless: !opts.headed });
    const clientBrowser = await clientEngine.launch({ headless: !opts.headed });

    const hostLogs = [];
    const clientLogs = [];
    let roomCode = null;
    let clientConnected = false;
    let clientFailed = false;

    const hostPage = await hostBrowser.newPage();
    const clientPage = await clientBrowser.newPage();

    hostPage.on('console', (msg) => {
        const clean = stripRichText(msg.text());
        hostLogs.push(`[${msg.type()}] ${clean}`);
        const match = clean.match(/Room\s+([A-Z0-9]{4,8})\s+created\./);
        if (match && !roomCode) roomCode = match[1];
    });
    hostPage.on('pageerror', (err) => hostLogs.push(`[pageerror] ${err.message}`));

    clientPage.on('console', (msg) => {
        const clean = stripRichText(msg.text());
        clientLogs.push(`[${msg.type()}] ${clean}`);
        if (clean.includes('Local connection state set to Started') || clean.includes('Peer Connection State changed to: connected')) {
            clientConnected = true;
        }
        if (clean.includes('Peer Connection State changed to: failed')) {
            clientFailed = true;
        }
    });
    clientPage.on('pageerror', (err) => clientLogs.push(`[pageerror] ${err.message}`));

    let passed = false;
    try {
        const hostUrl = buildTestUrl(baseUrl, opts, { autoHost: '1' });
        console.log(`[host] Opening ${hostUrl}`);
        await hostPage.goto(hostUrl, { waitUntil: 'domcontentloaded' });

        const roomDeadline = Date.now() + timeoutMs;
        while (!roomCode && Date.now() < roomDeadline) {
            await new Promise((r) => setTimeout(r, 250));
        }
        if (!roomCode) {
            throw new Error(`Host did not create a room within ${opts.timeoutSec}s`);
        }
        console.log(`[host] Room created: ${roomCode}`);

        const clientUrl = buildTestUrl(baseUrl, opts, { autoJoin: roomCode });
        console.log(`[client] Opening ${clientUrl}`);
        await clientPage.goto(clientUrl, { waitUntil: 'domcontentloaded' });

        const joinDeadline = Date.now() + timeoutMs;
        while (!clientConnected && !clientFailed && Date.now() < joinDeadline) {
            await new Promise((r) => setTimeout(r, 250));
        }

        if (clientConnected) {
            console.log(`PASS: ${label} connected to room ${roomCode}`);
            passed = true;
        } else {
            const reason = clientFailed ? 'ICE connection failed' : `Timed out after ${opts.timeoutSec}s`;
            console.error(`FAIL: ${label} (${reason})`);
        }
    } finally {
        if (!passed || opts.dump) {
            const hostDiag = await hostPage.evaluate(() => window.__lastWebRTCDiag || null).catch(() => null);
            const clientDiag = await clientPage.evaluate(() => window.__lastWebRTCDiag || null).catch(() => null);

            printDiagSummary('host', hostDiag);
            printDiagSummary('client', clientDiag);

            fs.mkdirSync(ARTIFACTS_DIR, { recursive: true });
            const stamp = new Date().toISOString().replace(/[:.]/g, '-');
            const slug = label.toLowerCase().replace(/[^a-z0-9]+/g, '-');
            const outPath = path.join(ARTIFACTS_DIR, `${stamp}_${slug}.json`);
            fs.writeFileSync(outPath, JSON.stringify({
                label,
                passed,
                roomCode,
                hostDiag,
                clientDiag,
                hostLogs,
                clientLogs,
            }, null, 2));
            console.log(`Saved test artifact: ${outPath}`);
        }

        await hostBrowser.close();
        await clientBrowser.close();
    }

    return passed;
}

async function main() {
    const opts = parseArgs(process.argv.slice(2));
    const staticServer = opts.url ? null : await startStaticServer(opts.buildDir, opts.port);
    const baseUrl = opts.url || staticServer.url;

    const scenarios = opts.both
        ? [
            { hostEngine: firefox, clientEngine: chromium, label: 'Firefox-Host_Chromium-Client' },
            { hostEngine: chromium, clientEngine: firefox, label: 'Chromium-Host_Firefox-Client' },
        ]
        : opts.reverse
            ? [{ hostEngine: chromium, clientEngine: firefox, label: 'Chromium-Host_Firefox-Client' }]
            : [{ hostEngine: firefox, clientEngine: chromium, label: 'Firefox-Host_Chromium-Client' }];

    let allPassed = true;
    try {
        for (const scenario of scenarios) {
            const ok = await runScenario(baseUrl, opts, scenario);
            if (!ok) allPassed = false;
        }
    } finally {
        if (staticServer) await staticServer.close();
    }

    process.exit(allPassed ? 0 : 1);
}

main().catch((err) => {
    console.error(err);
    process.exit(1);
});
