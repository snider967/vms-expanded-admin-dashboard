const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { test } = require("node:test");

const html = fs.readFileSync(path.join(__dirname, "../Pages/desk.html"), "utf8");
const script = html.match(/<script>([\s\S]+)<\/script>/)[1];
new vm.Script(script); // Check the complete embedded web page script parses.
const analysis = script.slice(script.indexOf("const DeskAnalysis"), script.indexOf("        const page = document"));
const desk = vm.runInNewContext(analysis + "\nDeskAnalysis");
const gib = 1024 ** 3;
const timestamp = offset => new Date(Date.UTC(2026, 10, 1 + offset)).toISOString();
const volume = available => ({ mount: "/mnt/media", fileSystem: "fuse.mergerfs", device: "0:72", total: 1000 * gib, available: available * gib });
const report = (offset, available) => ({ sampledAt: timestamp(offset), volumes: [volume(available)] });

test("live playback distinguishes paused sessions, remuxes, audio-only transcodes and video transcodes", () => {
    const item = { Name: "Example" };
    const streams = desk.livePlayback([
        { TranscodingInfo: { IsVideoDirect: false } },
        { NowPlayingItem: item, PlayState: { PlayMethod: "DirectPlay", IsPaused: true } },
        { NowPlayingItem: item, PlayState: { PlayMethod: "DirectStream" }, TranscodingInfo: { IsVideoDirect: true, IsAudioDirect: false, AudioCodec: "aac" } },
        { NowPlayingItem: item, TranscodingInfo: { IsVideoDirect: true, IsAudioDirect: true } },
        { NowPlayingItem: item, PlayState: { PlayMethod: "DirectStream" }, TranscodingInfo: { IsVideoDirect: false, VideoCodec: "h264" } },
        { NowPlayingItem: item, PlayState: { PlayMethod: "Transcode" }, TranscodingInfo: { IsVideoDirect: false } }
    ]);
    assert.equal(Array.from(streams, stream => stream.method).join(","), "Direct play,Audio transcode,Remux,Video transcode,Transcode");
    assert.equal(streams.filter(stream => stream.paused).length, 1);
    assert.equal(streams.filter(stream => stream.isTranscoding).length, 3);
    assert.equal(streams[1].acceleration, undefined);
    assert.equal(streams[3].acceleration, "Video acceleration unknown");
});

test("playback details use the selected media and audio source and show explicit acceleration evidence", () => {
    const item = { MediaSources: [{ Id: "other", Bitrate: 9000000 }, {
        Id: "selected", Bitrate: 4000000, MediaStreams: [
            { Type: "Video", Codec: "hevc" }, { Type: "Audio", Codec: "dts", Index: 1 },
            { Type: "Audio", Codec: "aac", Index: 2 }
        ]
    }] };
    const state = { MediaSourceId: "selected", AudioStreamIndex: 2 };
    const engine = { IsVideoDirect: false, VideoCodec: "h264", AudioCodec: "aac", Bitrate: 2000000,
        TranscodeReasons: ["VideoCodecNotSupported"] };
    const [direct, hardware, software, unknown] = desk.livePlayback([
        { NowPlayingItem: item, PlayState: { ...state, PlayMethod: "DirectPlay", IsPaused: false } },
        ...["qsv", "none", "unrecognized"].map(api => ({ NowPlayingItem: item, PlayState: state,
            TranscodingInfo: { ...engine, HardwareAccelerationType: api } }))
    ]);
    assert.equal(direct.videoCodec, "hevc");
    assert.equal(direct.audioCodec, "aac");
    assert.equal(direct.sourceBitrate, 4000000);
    assert.equal(direct.outputBitrate, null);
    assert.equal(direct.paused, false);
    assert.equal(hardware.acceleration, "Intel Quick Sync reported");
    assert.equal(hardware.outputBitrate, 2000000);
    assert.equal(hardware.reasons[0], "VideoCodecNotSupported");
    assert.equal(software.acceleration, "Software reported");
    assert.equal(unknown.acceleration, "Video acceleration unknown");
});

test("recent transcode rows show encoder evidence and only count matching error lines", () => {
    const hardware = desk.playbackLogSummary({ name: "FFmpeg.Transcode-phone.log",
        encoders: [{ encoder: "h264_qsv", acceleration: "Intel Quick Sync encoder" }], signalCount: 0 });
    assert.equal(hardware.title, "Transcode");
    assert.equal(hardware.encoder, "h264_qsv · Intel Quick Sync encoder");
    assert.equal(hardware.issue, null);
    const remux = desk.playbackLogSummary({ name: "FFmpeg.Remux-sample.log", encoders: [], signalCount: 2 });
    assert.equal(remux.title, "Remux");
    assert.equal(remux.encoder, "No video encoder identified");
    assert.equal(remux.issue, "2 matching error lines");
});

test("the raw log tail button works with Jellyfin Web's element creation shim", async () => {
    const createNode = () => ({
        children: [],
        append(...children) { this.children.push(...children); },
        setAttribute() {},
        addEventListener(_, handler) { this.click = handler; }
    });
    const requests = [];
    const context = {
        document: { createElement(tag, extension) {
            if (extension) extension.toLowerCase();
            return createNode();
        } },
        trendText: createNode,
        signal: new AbortController().signal,
        read: async (route, params) => {
            requests.push([route, params.name]);
            return { content: "first\rsecond\r\nthird", truncated: true };
        },
        problem: error => { throw error; }
    };
    const rawTailSource = script.slice(script.indexOf("        function rawPlaybackTail"), script.indexOf("        const arrProblems"));
    const rawPlaybackTail = vm.runInNewContext(rawTailSource + "\nrawPlaybackTail", context);
    const [button, feedback, raw] = rawPlaybackTail("FFmpeg.Transcode-test.log").children;
    assert.equal(raw.hidden, true);
    assert.equal(requests.length, 0);
    await button.click();
    assert.deepEqual(requests, [["RemoteAdminDesk/LogTail", "FFmpeg.Transcode-test.log"]]);
    assert.equal(raw.textContent, "first\nsecond\nthird");
    assert.equal(raw.hidden, false);
    assert.match(feedback.textContent, /96 KiB/);
    await button.click();
    assert.equal(raw.hidden, true);
    assert.equal(raw.textContent, "");
});

test("event charts distinguish capped dates, partially covered weeks, and observed zeroes", () => {
    const rows = [{ date: "2026-11-03", starts: 4 }, { date: "2026-11-04", starts: 3, signIns: 2 }];
    const daily = desk.trendRange(7, timestamp(6));
    const boundary = Date.parse("2026-11-03T02:00:00Z");
    const buckets = desk.trendBuckets(rows, daily, boundary, ["starts", "signIns"]);
    assert.equal(buckets.length, 7);
    assert.equal(buckets[2].values, null);
    assert.equal(Array.from(buckets.slice(3), bucket => bucket.values.join(":")).join(","), "3:2,0:0,0:0,0:0");
    const ninety = desk.trendRange(90, timestamp(6));
    const byWeek = desk.trendBuckets(rows, ninety, boundary, ["starts"]);
    assert.equal(byWeek.length, 13);
    assert.equal(byWeek.at(-1).covered, 4);
    assert.equal(byWeek.at(-1).length, 6);
    assert.equal(byWeek.at(-1).values[0], 3);
});

test("dense indexed history renders on every range, including older UTC buckets", () => {
    const measured = "2026-11-20T14:31:00Z";
    const days = [
        { date: "2026-11-20", movies: 121, episodes: 501 },
        { date: "2026-11-14", movies: 1 },
        { date: "2026-10-22", movies: 1 },
        { date: "2026-08-23", episodes: 1 }
    ];
    const hours = [{ hour: 23, movies: 121, episodes: 501 }];
    for (const [daysCount, expected] of [[1, 622], [7, 623], [30, 624], [90, 625]]) {
        const range = desk.trendRange(daysCount, measured);
        const buckets = desk.trendBuckets(range.hourly ? hours : days, range, range.start, ["movies", "episodes"]);
        assert.equal(buckets.reduce((sum, bucket) => sum + bucket.covered, 0), range.count);
        assert.equal(buckets.flatMap(bucket => bucket.values).reduce((sum, value) => sum + value, 0), expected);
    }
    const limitedBoundary = Date.parse("2026-11-20T13:00:00Z");
    const week = desk.trendRange(7, measured);
    assert(desk.trendBuckets(days, week, limitedBoundary, ["movies"]).every(bucket => bucket.values === null));
    const emptyWeek = desk.trendBuckets([], week, week.start, ["movies"]);
    assert(emptyWeek.every(bucket => bucket.covered === 1 && bucket.values[0] === 0));
});

test("event and storage selectors update their own charts and default storage to seven days", () => {
    const select = name => html.match(new RegExp('<select data-desk="' + name + '">([^<]*(?:<option[^>]+>[^<]*</option>)+)</select>'))[1];
    const options = name => Array.from(select(name).matchAll(/value="(\d+)"/g), match => Number(match[1]));
    assert.deepEqual(options("visual-window"), [1, 7, 30, 90]);
    assert.deepEqual(options("capacity-window"), [7, 30, 90]);
    assert.match(select("capacity-window"), /value="7" selected/);

    const start = script.indexOf('        field("visual-window").addEventListener');
    const end = script.indexOf('        async function restoreDashboard', start);
    const listeners = new Map();
    const rendered = [];
    vm.runInNewContext(script.slice(start, end), {
        field: name => ({ addEventListener: (event, fn) => {
            assert.equal(event, "change");
            listeners.set(name, fn);
        } }),
        renderEventCharts: () => rendered.push("events"),
        renderCapacityChart: () => rendered.push("storage")
    });
    listeners.get("capacity-window")();
    assert.deepEqual(rendered, ["storage"]);
    listeners.get("visual-window")();
    assert.deepEqual(rendered, ["storage", "events"]);
});

test("24-hour view uses rolling hourly buckets anchored to the source's collection time", () => {
    const measured = "2026-11-07T03:30:00Z";
    const range = desk.trendRange(1, measured);
    const rows = [{ hour: 0, movies: 4 }, { hour: 23, movies: 1, episodes: 2 }];
    const buckets = desk.trendBuckets(rows, range, Date.parse("2026-11-06T04:00:00Z"), ["movies", "episodes"]);
    assert.equal(new Date(buckets[0].start).toISOString(), "2026-11-06T03:30:00.000Z");
    assert.equal(buckets[0].values, null);
    assert.equal(buckets[1].values.join(":"), "0:0");
    assert.equal(buckets[23].values.join(":"), "1:2");
});

test("free-space trends leave missing readings blank and forecast only with total capacity and sufficient history", () => {
    const source = volume(435);
    const days = [[0, 500], [4, 480], [8, 460], [13, 435]].map(([offset, free]) =>
        ({ date: timestamp(offset).slice(0, 10), sampledAt: timestamp(offset), freeBytes: free * gib }));
    const sample = { mount: source.mount, days, totalBytes: source.total };
    const range = desk.trendRange(30, timestamp(13));
    const trend = desk.capacityTrend(sample, range);
    assert.equal(trend.observations, 4);
    assert(trend.buckets.some(bucket => bucket.values === null));
    assert.equal(trend.projection.results.find(result => result.window === 30).days, 67);
    const hourly = desk.capacityTrend({ mount: sample.mount, days: [{ ...days.at(-1), sampledAt: null }] },
        desk.trendRange(1, timestamp(13)));
    assert.equal(hourly.observations, 0);
    assert.equal(hourly.projection, null);
});

test("storage volumes sort by total capacity with a fallback for older charts", () => {
    const saved = [
        { mount: "/", totalBytes: 500 * gib, days: [{ freeBytes: 400 * gib }] },
        { mount: "/unknown", days: [{ freeBytes: 300 * gib }] },
        { mount: "/mnt/media", days: [{ freeBytes: 200 * gib }] }
    ];
    const ordered = desk.largestVolumesFirst(saved, [{ mount: "/mnt/media", total: 15 * 1024 * gib }]);
    assert.equal(Array.from(ordered, volume => volume.mount).join(","), "/mnt/media,/,/unknown");
    assert.equal(saved[0].mount, "/");
});

test("log analysis finds signatures, retains evidence, and respects its line budget", () => {
    const log = [
        "ignored: database disk image is malformed", "[12:00:03] [ERR] FFmpeg exited with code 1",
        "[12:01:00] [WRN] Something unexpected", "Conversion failed.", "Permission denied"
    ].join("\n");
    const outcome = desk.analyze(log, 4);
    assert.equal(outcome.offset, 1);
    assert.equal(outcome.levels.error, 1);
    assert.equal(outcome.levels.warning, 1);
    assert.equal(outcome.findings.find(value => value.title === "FFmpeg or encoder failure").count, 2);
    assert.equal(outcome.findings.find(value => value.title === "Permission or ownership issue").examples[0].line, 5);
    assert(!outcome.findings.some(value => /SQLite/.test(value.title)));
    const blankLines = desk.analyze("[12:00:03] [ERR] FFmpeg exited with code 1\n\n    \n");
    assert.equal(blankLines.lines, 1);
});

test("daily capacity readings forecast runway and reset after cleanup", () => {
    let history = [];
    for (const point of [[0, 500], [2, 480], [4, 460], [4, 444]]) {
        history = desk.recordStorage(history, report(...point));
    }
    assert.equal(history.length, 3);
    const result = desk.forecast(history, volume(460));
    assert.equal(result.results[0].rate, 10 * gib);
    assert.equal(result.results[0].days, 36);
    history = desk.recordStorage(history, report(5, 760));
    const after = desk.forecast(history, volume(760));
    assert(after.reset);
    assert.equal(after.series.length, 1);
    assert.equal(after.results.length, 0);
});

test("an incomplete or unmapped arrival sample cannot produce a capacity ETA", () => {
    const mount = { locations: [{ path: "/mnt/media/tv", mount: "/mnt/media" }] };
    const rows = desk.additions([1, 2, 3].map(n => ({ Name: "Test " + n, DateCreated: timestamp(n),
        MediaSources: [{ Path: "/mnt/media/tv/" + n, Size: 10 * gib, Protocol: "File" }] })));
    const now = Date.parse(timestamp(9));
    assert.equal(desk.arrivalRates(rows, mount, true, now).size, 0);
    assert.equal(desk.arrivalRates(rows, mount, false, now).get(volume(460).mount).rate, gib);
    assert.equal(desk.arrivalRates(rows, { locations: [] }, false, now).size, 0);
    rows[2].sources = rows[1].sources;
    assert.equal(desk.arrivalRates(rows, mount, false, now).get(volume(460).mount).rate, 20 * gib / 30);
});

test("popularity counts starts and unique users without counting stop events twice", () => {
    const report = desk.playbackSummary([
        { Type: "VideoPlayback", UserId: "a", ItemId: "film", Name: "Alice is playing A film on TV", Date: timestamp(1) },
        { Type: "VideoPlaybackStopped", UserId: "a", ItemId: "film", Date: timestamp(1) },
        { Type: "VideoPlayback", UserId: "b", ItemId: "film", Name: "Bob is playing A film on Web", Date: timestamp(2) },
        { Type: "AuthenticationSucceeded", UserId: "a" }
    ], [{ Id: "a", Name: "Alice" }]);
    assert.equal(report.starts, 2);
    assert.equal(report.stops, 1);
    assert.equal(report.titles[0].name, "A film");
    assert.equal(report.titles[0].viewers.size, 2);
    assert.equal(report.users[0].name, "Alice");
});

test("recent-media charts use date buckets and count distinct codecs per item", () => {
    const now = new Date(2026, 10, 18, 12).getTime();
    const today = new Date(now - 3600000).toISOString();
    const rows = [
        { date: today, sources: [
            { MediaStreams: [{ Type: "Video", Codec: "H264" }, { Type: "Video", Codec: "h264" }, { Type: "Audio", Codec: "aac" }] },
            { MediaStreams: [{ Type: "Video", Codec: "HEVC" }] }
        ] },
        { date: today, sources: [{ MediaStreams: [{ Type: "Video", Codec: "h264" }] }] },
        { date: new Date(now + 3600000).toISOString(), sources: [] }
    ];
    assert.equal(desk.codecCounts(rows).get("h264"), 2);
    assert.equal(desk.codecCounts(rows).get("hevc"), 1);
    assert.equal(desk.codecCounts(rows).has("aac"), false);
    const bars = desk.recentDayCounts(rows, now);
    assert.equal(bars.length, 7);
    assert.equal(bars.at(-1).value, 2);
    assert.equal(bars.slice(0, -1).reduce((sum, bar) => sum + bar.value, 0), 0);
});

test("all dashboard tab buttons point to distinct labelled panels", () => {
    const tabs = [...html.matchAll(/id="(rad-tab-[a-z]+)" role="tab" aria-controls="(rad-panel-[a-z]+)"/g)];
    assert.equal(tabs.length, 7);
    assert.equal(new Set(tabs.map(tab => tab[2])).size, tabs.length);
    for (const [, button, panel] of tabs) {
        assert(html.includes(`id="${panel}" role="tabpanel" aria-labelledby="${button}"`));
    }
    assert.match(html, /id="rad-tab-pipeline"[^>]* hidden>/);
    assert.match(html, /id="rad-panel-pipeline"[^>]* hidden>/);
    assert.match(script, /tabs.filter\(candidate => !candidate.hidden\)/);
    assert.match(script, /pipelineTab.hidden = access.mediaManagementEnabled !== true/);
});


test("compatibility accepts omitted zero parts and rejects untested Jellyfin releases", () => {
    assert.equal(desk.matchesVersion("12.4", "12.4.0"), true);
    assert.equal(desk.matchesVersion("12.4.0.0", "12.4.0"), true);
    assert.equal(desk.matchesVersion("12.4.1", "12.4.0"), false);
    assert.equal(desk.matchesVersion("12.5.0", "12.4.0"), false);
    assert.equal(desk.matchesVersion("12.4.0-rc1", "12.4.0"), false);
    assert.equal(desk.matchesVersion("12.4.0", null), false);
});

test("historical activity distinguishes successful logins, connections, and streaming", () => {
    const now = Date.parse(timestamp(10));
    const data = desk.playbackSummary([
        { Type: "AuthenticationSucceeded", UserId: "user", Date: timestamp(9) },
        { Type: "SessionStarted", UserId: "user", Date: timestamp(9) },
        { Type: "VideoPlayback", UserId: "user", Date: timestamp(9) },
        { Type: "VideoPlaybackStopped", UserId: "user", Date: timestamp(9) },
        { Type: "AuthenticationFailed", UserId: "user", Date: timestamp(9) }
    ], [{ Id: "user", Name: "Lab user" }]);
    assert.equal(data.logins, 1);
    assert.equal(data.sessions, 1);
    assert.equal(data.starts, 1);
    assert.equal(data.stops, 1);
    assert.equal(data.users[0].logins, 1);
    assert.equal(data.users[0].sessions, 1);
    const buckets = desk.activityBuckets(data.events, 7, now);
    assert.equal(buckets.reduce((n, bucket) => n + bucket.logins + bucket.sessions + bucket.starts, 0), 3);
});

test("Media Management UI uses the saved cache and clears secret inputs after loading or saving", async () => {
    const calls = [];
    const data = {
        enabled: true,
        integrations: [{ id: "sonarr", name: "Sonarr", enabled: true, authenticationModes: ["ApiKey"], authentication: "ApiKey",
            baseUrl: "https://service.example/base/", credentialConfigured: true, pollSeconds: 300, timeoutSeconds: 10 }]
    };
    const fields = new Map();
    const listeners = new Map();
    const makeElement = () => ({
        value: "", checked: false, hidden: true, children: [],
        addEventListener(event, callback) { this[event] = callback; },
        replaceChildren(...children) {
            this.children = children;
            if (children[0]?.value) this.value = children[0].value;
        },
        querySelectorAll() { return []; },
        append(...children) { this.children.push(...children); },
        dataset: {}
    });
    const field = name => {
        if (!fields.has(name)) {
            const element = makeElement();
            element.addEventListener = (event, callback) => listeners.set(name + ":" + event, callback);
            fields.set(name, element);
        }
        return fields.get(name);
    };
    const pipelineTab = { hidden: true };
    const isolated = script.slice(script.indexOf('const pipelinePath ='), script.indexOf('async function activate()'));
    const harness = {
        field, pipelineTab, pipelineConfig: null, pipelineBusy: false, signal: { aborted: false },
        status: (key, value) => { field(key).textContent = value; },
        document: { createElement: makeElement, createDocumentFragment: makeElement },
        report: { playback: { active: 1, transcodes: 0, sampledAt: timestamp(1) } },
        formatDate: () => "sampled", problem: error => error.message, console,
        read: async (url, params, max, payload, method) => {
            calls.push({ url, payload, method: method || (payload ? "PUT" : "GET") });
            if (url.endsWith("/Status"))
                return { enabled: true, settingsAvailable: true, persistenceAvailable: true, services: [] };
            return data;
        }
    };
    vm.runInNewContext(isolated, harness);
    await listeners.get("pipeline-config-load:click")();
    assert.equal(pipelineTab.hidden, false);
    assert.equal(field("pipeline-secret").value, "");
    assert.equal(field("pipeline-username").value, "");
    await listeners.get("pipeline-reload:click")();
    assert.ok(calls.some(call => /\/Status$/.test(call.url)), "Refresh reads the saved status");
    assert.ok(calls.every(call => call.method === "GET" || call.payload), "Refresh only reads");
    assert.match(field("pipeline-jellyfin").textContent, /1 active stream ·/);
    assert.equal(calls.filter(call => call.method === "POST").length, 0);

    field("pipeline-secret").value = "synthetic-replacement";
    listeners.get("pipeline-service-form:submit")({ preventDefault() {} });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(calls.at(-1).payload.credential, "synthetic-replacement");
    assert.equal(field("pipeline-secret").value, "");
    assert.equal(field("pipeline-config-status").textContent, "Sonarr saved. Polling is on; the first check runs now.");

    // 0.8.0.1: saving a key with polling left off says so (Vivian's first setup missed the checkbox).
    data.integrations[0].enabled = false;
    listeners.get("pipeline-service-form:submit")({ preventDefault() {} });
    await new Promise(resolve => setImmediate(resolve));
    assert.match(field("pipeline-config-status").textContent, /^Sonarr saved, but polling is off\. Tick .Enable polling for this service. and save to start checks\.$/);
    data.integrations[0].credentialConfigured = false;
    listeners.get("pipeline-service-form:submit")({ preventDefault() {} });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(field("pipeline-config-status").textContent, "Sonarr saved. Add its credentials and enable polling to start checks.");
});

test("Ages under an hour read in minutes, not \"0 h old\"", () => {
    const isolated = script.slice(script.indexOf("function ageText"), script.indexOf("// Sonarr downloads: which episodes"));
    const context = {};
    vm.runInNewContext(isolated, context);
    const now = Date.parse("2026-12-09T22:00:00Z");
    const ago = minutes => new Date(now - minutes * 60000).toISOString();
    assert.equal(context.ageText(ago(0.2), now), "just now");
    assert.equal(context.ageText(ago(7), now), "7 min old");
    assert.equal(context.ageText(ago(59), now), "59 min old");
    assert.equal(context.ageText(ago(60), now), "1 h old");
    assert.equal(context.ageText(ago(47 * 60), now), "47 h old");
    assert.equal(context.ageText(ago(72 * 60), now), "3 days old");
    assert.equal(context.ageText(null, now), null);
    assert.equal(context.ageText(ago(-10), now), null, "future times are not shown");
});

test("Collapsed service cards say when credentials are rejected, and long titles wrap", () => {
    const isolated = script.slice(script.indexOf("function serviceHeadline"), script.indexOf("// ---- Media Management presentation"));
    const context = { pipelineLabel: value => ({ reachable: "Reachable", tested: "Tested version", unknown: "Unknown" })[value] || value };
    vm.runInNewContext(isolated, context);
    const headline = context.serviceHeadline;
    assert.equal(headline({ state: "observed", latest: { connectivity: "reachable", compatibility: "tested", access: "authenticated" }, nextPollAt: "x" }),
        "Reachable · Tested version");
    assert.equal(headline({ state: "observed", latest: { connectivity: "reachable", compatibility: "unknown", access: "authenticationFailed" }, nextPollAt: null }),
        "Credentials rejected · checks paused · re-enter the key in settings");
    assert.equal(headline({ state: "observed", latest: { connectivity: "reachable", compatibility: "unknown", access: "authorizationFailed" }, nextPollAt: "x" }),
        "Access denied · check the account's permissions");
    assert.equal(headline({ state: "waiting", latest: null }), "waiting");
    assert.equal(headline({ state: "observed", stale: true, latest: { connectivity: "reachable", compatibility: "tested", access: "authenticated" }, nextPollAt: "x" }),
        "Reachable · Tested version · Last usable data is stale");
    assert.match(html, /\.rad-row-title, #remoteAdminDesk \.rad-row-detail \{ overflow-wrap: anywhere; \}/, "release names without spaces must wrap on phones");
    assert.ok(!html.includes("Set the diagnostics webhook in Settings."), "the webhook hint must not read like a missing setting");
});

test("Media Management labels live-validated versions and new queue and indexer diagnostics", () => {
    const words = html.slice(html.indexOf("const pipelineWords"), html.indexOf("const pipelineLabel"));
    assert.match(words, /tested: "Tested version"/);
    const diagnostics = html.slice(html.indexOf("const pipelineDiagnostics"), html.indexOf("function resetPipelineSecrets"));
    for (const code of ["unknown-queue-status", "incomplete-indexer-statistics", "response-limit"])
        assert.ok(diagnostics.includes(`"${code}"`), `missing explanation for ${code}`);
});

// ---- 0.8.1.0 Media Management views: a small fake DOM shared by the tests below ----
function fakeDom() {
    const fields = new Map();
    const listeners = new Map();
    const matches = (node, selector) => selector === "details[open]" ? node.tagName === "DETAILS" && node.open
        : selector === "button" ? node.tagName === "BUTTON"
        : selector.startsWith(".") ? String(node.className || "").split(" ").includes(selector.slice(1)) : false;
    const make = (tag = "div") => ({
        tagName: String(tag).toUpperCase(), value: "", checked: false, hidden: false, disabled: false, open: false,
        children: [], dataset: {}, style: {}, attributes: {}, listeners: {}, className: "", type: "",
        get textContent() { return this._text ?? this.children.map(child => child.textContent ?? "").join(""); },
        set textContent(value) { this._text = String(value); this.children = []; },
        get childNodes() { return this.children; },
        addEventListener(event, callback) { this.listeners[event] = callback; },
        setAttribute(name, value) { this.attributes[name] = value; },
        append(...nodes) { for (const node of nodes) node?.fragment ? this.children.push(...node.children) : this.children.push(node); },
        replaceChildren(...nodes) { this.children = []; this._text = undefined; this.append(...nodes); },
        querySelectorAll(selector) {
            const found = [];
            const walk = node => { for (const child of node.children || []) { if (matches(child, selector)) found.push(child); walk(child); } };
            walk(this);
            return found;
        },
        focus() {}
    });
    const document = { createElement: make, createDocumentFragment: () => Object.assign(make("fragment"), { fragment: true }) };
    const field = name => {
        if (!fields.has(name)) {
            const element = make();
            element.addEventListener = (event, callback) => listeners.set(name + ":" + event, callback);
            fields.set(name, element);
        }
        return fields.get(name);
    };
    const row = (title, detail) => {
        const fragment = document.createDocumentFragment();
        const heading = make("span"); heading.className = "rad-row-title"; heading.textContent = title; fragment.append(heading);
        if (detail) { const note = make("span"); note.className = "rad-row-detail"; note.textContent = detail; fragment.append(note); }
        return fragment;
    };
    const chart = (title, data, maximum) => Object.assign(make("figure"), { chart: true, title, data, maximum, _text: title });
    const setList = (name, rows) => field(name).replaceChildren(...rows.map(item => { const li = make("li"); li.append(item); return li; }));
    const find = (node, test) => { for (const child of node.children || []) { if (test(child)) return child; const deep = find(child, test); if (deep) return deep; } return null; };
    const all = (node, test, out = []) => { for (const child of node.children || []) { if (test(child)) out.push(child); all(child, test, out); } return out; };
    const byClass = (node, name) => all(node, child => String(child.className || "").split(" ").includes(name));
    return { fields, listeners, field, document, row, chart, setList, find, all, byClass };
}

function mediaHarness(dom, read, extra = {}) {
    return {
        field: dom.field, document: dom.document, row: dom.row, chart: dom.chart, setList: dom.setList,
        status: (key, value) => { dom.field(key).textContent = value; },
        pipelineTab: { hidden: false }, pipelineConfig: null, pipelineBusy: false, signal: { aborted: false },
        report: { playback: { active: 1, transcodes: 0, sampledAt: "x" } }, selectTab: () => {},
        bytes: value => (value / 1024 ** 3).toFixed(1) + " GiB", formatDate: () => "sampled", problem: error => error.message,
        confirm: () => true, console, Intl, read, ...extra
    };
}

const observation = (capabilities, extra = {}) => ({ connectivity: "reachable", access: "authenticated", compatibility: "tested",
    health: "healthy", applicationVersion: "4.0.20", observedAt: new Date(Date.now() - 3 * 60000).toISOString(), capabilities, ...extra });
const metricCap = (key, metrics, status = "available") => ({ key, status, metrics: Object.entries(metrics).map(([name, value]) => ({ name, value })) });
const statusView = () => ({ enabled: true, settingsAvailable: true, persistenceAvailable: true, services: [
    { id: "sonarr", state: "observed", nextPollAt: "x", latest: observation([metricCap("queue", { queueTotal: 1075 }), metricCap("missingEpisodes", { missingMonitoredEpisodes: 6599 }), metricCap("health", { warnings: 2, errors: 0 })], { health: "degraded" }) },
    { id: "bazarr", state: "observed", nextPollAt: null, firstFailureAt: "2026-12-10T01:40:40Z", latest: observation([], { access: "authenticationFailed", compatibility: "unknown" }) },
    { id: "seerr", state: "observed", nextPollAt: "x", latest: observation([metricCap("requests", { pendingRequests: 3, processingRequests: 184 })]) },
    { id: "qbittorrent", state: "observed", nextPollAt: "x", latest: observation([metricCap("transferRates", { downloadBytesPerSecond: 0, uploadBytesPerSecond: 2048 }), metricCap("transfers", { sampleActiveDownloads: 0, sampleStalled: 11, sampleErrors: 10 })]) }
] });
const pipelineView = () => ({ generatedAt: "2026-12-09T16:00:00Z", severityCounts: { problem: 2, attention: 1, info: 1 },
    sources: [{ service: "sonarr", status: "read", rows: 2000, totalRecords: 2400, truncated: true },
        { service: "radarr", status: "unavailable", rows: 0, totalRecords: 0, truncated: false, diagnosticCode: "authentication-failed" }],
    downloads: [
        { service: "sonarr", key: "a".repeat(40), title: "<img src=x onerror=alert(1)> Show S01", items: 12, stage: "missingFiles", severity: "problem",
            added: "2026-10-08T16:00:00Z", size: 20 * gib, detail: "qBittorrent is reporting missing files", itemIds: [11, 12], episodes: "S01E01–E12 · absolute <b>1–12</b>",
            torrent: { state: "missingFiles", progress: 0.5, downloadBytesPerSecond: 0, seeds: 0 } },
        { service: "radarr", key: "b".repeat(40), title: "Movie 2026", items: 1, stage: "importBlocked", severity: "problem", added: "2026-12-01T10:00:00Z", size: 4 * gib, itemIds: [77] },
        { service: "radarr", key: "c".repeat(40), title: "Stalled 2025", items: 1, stage: "stalled", severity: "attention", added: "2026-12-09T10:00:00Z",
            torrent: { state: "stalledDL", progress: 0.1, downloadBytesPerSecond: 3 * 1024 * 1024, seeds: 2 } },
        { service: "sonarr", key: "row:9", title: "Healthy S02E01", items: 1, stage: "downloading", severity: "info", itemIds: [] }
    ] });
const isolatedMedia = () => script.slice(script.indexOf('const pipelinePath ='), script.indexOf('async function activate()'));

test("Overview shows a Media Management summary only while the feature is enabled", async () => {
    const dom = fakeDom();
    const calls = [];
    const harness = mediaHarness(dom, async url => {
        calls.push(url);
        if (url.endsWith("/Status")) return statusView();
        if (url.endsWith("/Pipeline")) return pipelineView();
        throw new Error("unexpected " + url);
    });
    vm.runInNewContext(isolatedMedia(), harness);
    harness.pipelineTab.hidden = true;
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.equal(dom.field("overview-media").hidden, true);
    assert.equal(calls.length, 0, "no Media Management reads while the feature is off");

    harness.pipelineTab.hidden = false;
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.equal(dom.field("overview-media").hidden, false);
    assert.deepEqual(calls, ["RemoteAdminDesk/MediaManagement/Status", "RemoteAdminDesk/MediaManagement/Pipeline"], "only the two cheap reads");
    const tiles = dom.field("overview-media-metrics").children.map(tile => [tile.children[0].textContent, tile.children[1].textContent, tile.dataset.tone]);
    assert.deepEqual(tiles, [["3/4", "Services working", "critical"], ["2", "Downloads with problems", "critical"], ["1", "Need attention", "warning"], ["3", "Pending requests", "warning"]]);
    assert.match(dom.field("overview-media-status").textContent, /^3 of 4 services working · 4 downloads in the queues · checked /);
    const services = dom.field("overview-media-services").children.map(item => item.textContent);
    assert.equal(services[0], "SonarrWarnings1,075 in queue · 6,599 missing episodes · 2 health warning(s)");
    assert.equal(services[1], "BazarrCredentialsCredentials rejected · checks paused · re-enter the key in settings");
    assert.match(services[3], /^qBittorrentWarnings↓ 0 B\/s ↑ 2 KiB\/s · 0 active · 11 stalled · 10 errored$/, "errored torrents make qBittorrent a warning");
    const stages = dom.field("overview-media-stages").children[0];
    assert.equal(stages.title, "Red: problems · amber: needs attention");
    assert.equal(JSON.stringify(stages.data.map(point => [point.label, point.value, point.tone])),
        JSON.stringify([["Files missing in qBittorrent", 1, "critical"], ["Import needs attention", 1, "critical"], ["Stalled", 1, "warning"]]));

    // A failed read explains itself instead of leaving stale numbers.
    harness.read = async () => { throw Object.assign(new Error("HTTP 503"), { status: 503 }); };
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.match(dom.field("overview-media-status").textContent, /^Media Management could not be read\./);
});

test("Service cards show a status pill, the key numbers and why a service is failing", async () => {
    const dom = fakeDom();
    const harness = mediaHarness(dom, async url => url.endsWith("/Status") ? statusView() : {});
    vm.runInNewContext(isolatedMedia(), harness);
    vm.runInNewContext("renderPipeline(" + JSON.stringify(statusView()) + ")", harness);
    assert.equal(dom.field("pipeline-summary").textContent, "3 of 4 services working");
    const cards = dom.field("pipeline-services").children;
    assert.deepEqual(cards.map(card => [card.dataset.service, card.dataset.tone]), [["sonarr", "warning"], ["bazarr", "critical"], ["seerr", "ok"], ["qbittorrent", "warning"]]);
    const summary = card => card.children[0];
    assert.equal(dom.byClass(summary(cards[0]), "rad-pill")[0].textContent, "Warnings");
    assert.equal(dom.byClass(summary(cards[0]), "rad-row-detail")[0].textContent, "1,075 in queue · 6,599 missing episodes · 2 health warning(s)");
    assert.match(dom.byClass(summary(cards[0]), "rad-note")[0].textContent, /^v4\.0\.20 · tested version · checked 3 min ago$/);
    assert.equal(dom.byClass(summary(cards[1]), "rad-row-detail")[0].textContent, "Credentials rejected · checks paused · re-enter the key in settings");
    assert.equal(dom.byClass(summary(cards[2]), "rad-row-detail")[0].textContent, "3 pending · 184 processing");
    const retest = dom.find(cards[0], node => node.tagName === "BUTTON");
    assert.equal(retest.className, "emby-button raised");
    const tiles = dom.field("pipeline-metrics").children.map(tile => tile.children[0].textContent);
    assert.deepEqual(tiles, ["3/4", "—", "—", "3"], "download tiles wait for the queue read");
});

test("Downloads chart stages, filter, sort, cap the list, and render text only", async () => {
    const dom = fakeDom();
    const calls = [];
    const harness = mediaHarness(dom, async (url, params) => {
        calls.push({ url, params });
        if (url.endsWith("Actions/Settings")) return { enabled: [], available: [] };
        return pipelineView();
    });
    vm.runInNewContext(isolatedMedia(), harness);
    await dom.listeners.get("downloads-load:click")();
    assert.match(calls.at(-1).url, /MediaManagement\/Pipeline$/);
    const summary = dom.field("downloads-summary").textContent;
    assert.match(summary, /^4 downloads · 2 with problems · 1 needing attention/);
    assert.match(summary, /Radarr unavailable \(Check the saved credentials\.\)/);
    assert.match(summary, /Sonarr queue truncated at 2000 of 2400 rows/);
    assert.equal(dom.field("downloads-toolbar").hidden, false);
    assert.equal(dom.field("downloads-stages").children[0].title, "By stage · red: problems, amber: needs attention");
    let items = dom.field("downloads-list").children;
    assert.deepEqual(items.map(item => item.dataset.severity), ["problem", "problem", "attention"], "problems first, healthy hidden");
    const first = items[0];
    assert.equal(dom.byClass(first, "rad-row-title")[0].textContent, "<img src=x onerror=alert(1)> Show S01");
    assert.equal(dom.byClass(first, "rad-pill")[0].textContent, "Problem");
    assert.match(dom.byClass(first, "rad-row-detail")[0].textContent, /^Sonarr · Files missing in qBittorrent · 12 queue items · \d+ days old · 20\.0 GiB · qBittorrent is reporting missing files$/);
    assert.equal(dom.byClass(first, "rad-progress")[0].children[0].style.width, "50%");
    assert.equal(dom.byClass(first, "rad-progress")[0].children[0].dataset.done, undefined);
    assert.equal(dom.byClass(first, "rad-episodes")[0].children[1].textContent, "S01E01–E12 · absolute <b>1–12</b>");
    assert.match(dom.byClass(items[2], "rad-row-detail").map(node => node.textContent).join(" | "), /qBittorrent Stalled DL 10% at 3\.0 MiB\/s, 2 seeds/);

    dom.field("downloads-filter").value = "problem";
    dom.field("downloads-sort").value = "largest";
    dom.listeners.get("downloads-filter:change")();
    items = dom.field("downloads-list").children;
    assert.deepEqual(items.map(item => dom.byClass(item, "rad-row-title")[0].textContent), ["<img src=x onerror=alert(1)> Show S01", "Movie 2026"]);
    dom.field("downloads-sort").value = "newest";
    dom.listeners.get("downloads-sort:change")();
    assert.equal(dom.byClass(dom.field("downloads-list").children[0], "rad-row-title")[0].textContent, "Movie 2026");
    dom.field("downloads-filter").value = "all";
    dom.field("downloads-service").value = "radarr";
    dom.listeners.get("downloads-service:change")();
    assert.deepEqual(dom.field("downloads-list").children.map(item => item.dataset.severity), ["problem", "attention"]);
    dom.field("downloads-service").value = "";
    dom.listeners.get("downloads-service:change")();
    assert.equal(dom.field("downloads-list").children.length, 4);
    assert.equal(dom.field("downloads-more").hidden, true);

    const many = pipelineView();
    many.downloads = Array.from({ length: 130 }, (_, index) => ({ ...many.downloads[1], key: index.toString(16).padStart(40, "0"), title: "Movie " + index }));
    vm.runInNewContext("renderDownloads(" + JSON.stringify(many) + ")", harness);
    assert.equal(dom.field("downloads-list").children.length, 100);
    assert.equal(dom.field("downloads-more").textContent, "Showing the first 100 of 130 matching downloads.");

    dom.field("downloads-service").value = "sonarr";
    dom.field("downloads-filter").value = "problem";
    vm.runInNewContext("renderDownloads(" + JSON.stringify({ ...pipelineView(), downloads: [] }) + ")", harness);
    assert.equal(dom.field("downloads-list").children[0].textContent, "The queues are empty.");
    assert.equal(dom.field("downloads-toolbar").hidden, true);
    const renderer = script.slice(script.indexOf("function renderDownloads"), script.indexOf("let enabledActions"));
    assert.ok(!renderer.includes("innerHTML"), "download rows must be rendered as text");
});

test("Guarded actions sit in a Jellyfin-styled action row, confirm the server preview and explain refusals", async () => {
    const dom = fakeDom();
    const calls = [];
    let enabled = ["arr-search", "torrent-recheck", "torrent-resume", "arr-import"];
    let confirmAnswer = true;
    let executeStatus = 0;
    const confirms = [];
    const view = { generatedAt: "2026-12-09T16:00:00Z", sources: [], severityCounts: { problem: 2 }, downloads: [
        { service: "sonarr", key: "a".repeat(40), title: "T a", items: 2, stage: "missingFiles", severity: "problem", added: "2026-12-01T00:00:00Z", itemIds: [11, 12],
            torrent: { state: "pausedDL", progress: 0.2, downloadBytesPerSecond: 0 } },
        { service: "sonarr", key: "row:9", title: "T row", items: 2, stage: "importBlocked", severity: "problem", added: "2026-12-01T00:00:00Z", itemIds: [] }
    ] };
    const harness = mediaHarness(dom, async (url, params, max, payload, method) => {
        calls.push({ url, payload, method });
        if (url.endsWith("Actions/Settings")) return { enabled, available: ["arr-search", "torrent-recheck", "torrent-resume", "arr-import", "seerr-approve", "seerr-decline"] };
        if (url.endsWith("Actions/Preview")) return { action: payload.action, title: "T", description: "Ask Sonarr to search again for 2 episode(s) in this download.", token: "tok-" + payload.action };
        if (url.endsWith("Actions/Execute")) {
            if (executeStatus) throw Object.assign(new Error("x"), { status: executeStatus });
            return { outcome: "completed" };
        }
        return view;
    }, { confirm: message => { confirms.push(message); return confirmAnswer; } });
    vm.runInNewContext(isolatedMedia(), harness);
    await dom.listeners.get("downloads-load:click")();
    const [hashed, rowKeyed] = dom.field("downloads-list").children;
    const buttons = item => dom.all(item, node => node.tagName === "BUTTON");
    assert.deepEqual(buttons(hashed).map(button => button.textContent), ["Search again", "Recheck torrent", "Resume torrent"]);
    assert.ok(buttons(hashed).every(button => button.className === "emby-button raised"));
    assert.equal(dom.byClass(hashed, "rad-row-actions").length, 1);
    assert.deepEqual(buttons(rowKeyed), [], "no item IDs and no hash means no actions");

    const search = buttons(hashed)[0];
    await search.listeners.click();
    assert.deepEqual({ ...calls.find(call => call.url.endsWith("Actions/Preview")).payload }, { action: "arr-search", key: "a".repeat(40) });
    assert.match(confirms[0], /^Ask Sonarr to search again for 2 episode\(s\)/);
    assert.deepEqual({ ...calls.at(-1).payload }, { token: "tok-arr-search" });
    assert.match(dom.field("downloads-summary").textContent, /^Sent: Ask Sonarr/);
    confirmAnswer = false;
    const before = calls.length;
    await search.listeners.click();
    assert.ok(!calls.slice(before).some(call => call.url.endsWith("Actions/Execute")), "a cancelled confirmation must not execute");
    assert.equal(dom.field("downloads-summary").textContent, "Action cancelled.");
    confirmAnswer = true;
    executeStatus = 410;
    await search.listeners.click();
    assert.match(dom.field("downloads-summary").textContent, /confirmation expired/);
    executeStatus = 502;
    await search.listeners.click();
    assert.match(dom.field("downloads-summary").textContent, /refused or could not complete/);

    // Busy: a second action while one runs is explained, not silently dropped.
    harness.pipelineBusy = true;
    vm.runInNewContext("pipelineBusy = true", harness);
    await search.listeners.click();
    assert.equal(dom.field("downloads-summary").textContent, "Another Media Management check is still running. Try again in a moment.");
    vm.runInNewContext("pipelineBusy = false", harness);

    enabled = ["torrent-recheck"];
    await dom.listeners.get("downloads-load:click")();
    assert.deepEqual(buttons(dom.field("downloads-list").children[0]).map(button => button.textContent), ["Recheck torrent"]);
    dom.field("action-arr-search").checked = true;
    dom.field("action-torrent-recheck").checked = true;
    dom.listeners.get("actions-form:submit")({ preventDefault() {} });
    await new Promise(resolve => setImmediate(resolve));
    const saved = calls.filter(call => call.url.endsWith("Actions/Settings") && call.payload).at(-1);
    assert.deepEqual([...saved.payload.enabled], ["arr-search", "torrent-recheck"]);
});

test("Local helper jobs chart coverage, show helper status pills and explain when off", async () => {
    const dom = fakeDom();
    let response = { subtitleCoverage: { status: "read", generatedAt: "2026-12-09T15:05:00Z", stale: true, discoveredFiles: 8348,
        externalCandidates: 4109, embeddedCandidates: 812, statusCounts: { external_candidate: 4109, no_candidate: 3427, embedded_only: 812 } }, helpers: [] };
    const harness = mediaHarness(dom, async url => { assert.match(url, /MediaManagement\/LocalTools$/); return response; });
    vm.runInNewContext(isolatedMedia(), harness);
    await dom.listeners.get("coverage-load:click")();
    assert.match(dom.field("coverage-summary").textContent, /^4,109 of 8,348 video files have an external SRT candidate \(49%\) · 812 have an embedded candidate · Audit sampled \(stale\)$/);
    const coverage = dom.field("coverage-chart").children[0];
    assert.equal(coverage.maximum, 8348);
    assert.equal(JSON.stringify(coverage.data.map(point => [point.label, point.detail])), JSON.stringify([["External SRT candidate", "4,109 · 49%"], ["Embedded candidate", "812 · 10%"]]));
    const counts = dom.field("coverage-counts").children[0];
    assert.equal(JSON.stringify(counts.data.map(point => [point.label, point.detail, point.tone ?? null])),
        JSON.stringify([["External candidate", "4,109 files", null], ["No candidate", "3,427 files", "warning"], ["Embedded only", "812 files", null]]));
    vm.runInNewContext("renderCoverage(" + JSON.stringify({ subtitleCoverage: { ...response.subtitleCoverage, statusCounts: { srt_candidate: 5, srt_invalid_or_requirement_unmet: 2 } } }) + ")", harness);
    assert.equal(JSON.stringify(dom.field("coverage-counts").children[0].data.map(point => point.label)), JSON.stringify(["SRT candidate", "SRT invalid or requirement unmet"]));

    const hour = new Date(Date.now() - 2 * 3600e3).toISOString();
    response = { subtitleCoverage: { status: "unavailable", diagnosticCode: "permission-denied", statusCounts: {} }, helpers: [
        { helper: "config-backup", label: "Config backup", status: "read", outcome: "ok", updatedAt: hour, stale: false, counts: { archives: 7 } },
        { helper: "srt-acquisition", label: "SRT acquisition", status: "read", outcome: "failed", updatedAt: hour, lastSuccessAt: hour, stale: true, diagnosticCode: "provider-timeout", counts: { submitted: 0 } },
        { helper: "queue-rotation", label: "qBittorrent queue rotation", status: "unavailable", diagnosticCode: "not-set-up", counts: {} }
    ] };
    await dom.listeners.get("coverage-load:click")();
    assert.equal(dom.field("coverage-summary").textContent, "Jellyfin cannot read the coverage file.");
    assert.equal(dom.field("coverage-chart").children.length, 0);
    const helpers = dom.field("helpers-list").children;
    assert.deepEqual(helpers.map(item => [dom.byClass(item, "rad-pill")[0].textContent, dom.byClass(item, "rad-pill")[0].dataset.tone, item.dataset.severity]),
        [["OK", "ok", "info"], ["Failed (stale)", "critical", "problem"], ["Not set up", "neutral", undefined]]);
    assert.equal(dom.byClass(helpers[0], "rad-row-detail")[0].textContent, "updated 2 h old · Archives 7");
    assert.equal(dom.byClass(helpers[2], "rad-row-detail")[0].textContent, "status files not set up yet");

    response = { enabled: false, subtitleCoverage: { status: "disabled", statusCounts: {} }, helpers: [] };
    await dom.listeners.get("coverage-load:click")();
    assert.match(dom.field("coverage-summary").textContent, /^Local helper jobs are turned off\./);
    assert.equal(dom.field("helpers-list").children.length, 0);
    for (const name of ["pipeline-alerts", "pipeline-local-tools"]) assert.ok(html.includes('data-desk="' + name + '"'), name + " switch missing");
    assert.match(script, /mediaAlerts: field\("pipeline-alerts"\)\.checked, localTools: field\("pipeline-local-tools"\)\.checked/);
});

test("Requests show type pills, Approve/Decline only when enabled, and Retry import explains rejections", async () => {
    const dom = fakeDom();
    const calls = [];
    let enabled = [];
    let previewStatus = 0;
    let requests = { status: "read", total: 25, requests: [
        { id: 41, type: "movie", title: "<b>The Matrix</b>", year: 1999, seasons: [], is4k: false, requestedBy: "Kid", requestedAt: new Date(Date.now() - 3 * 864e5).toISOString() },
        { id: 42, type: "tv", title: "Show", year: null, seasons: [1, 2], is4k: true, requestedBy: null, requestedAt: null }
    ] };
    const view = { generatedAt: "2026-12-09T16:00:00Z", sources: [], severityCounts: { problem: 2 }, downloads: [
        { service: "radarr", key: "b".repeat(40), title: "Movie", items: 1, stage: "importBlocked", severity: "problem", itemIds: [77] },
        { service: "sonarr", key: "row:5", title: "No hash", items: 1, stage: "importBlocked", severity: "problem", itemIds: [] }
    ] };
    const harness = mediaHarness(dom, async (url, params, max, payload) => {
        calls.push({ url, payload });
        if (url.endsWith("Actions/Settings")) return { enabled, available: [] };
        if (url.endsWith("Actions/Preview")) {
            if (previewStatus) throw Object.assign(new Error("x"), { status: previewStatus });
            return { action: payload.action, title: "T", description: "Approve this movie request in Seerr.", token: "tok" };
        }
        if (url.endsWith("Actions/Execute")) return { outcome: "completed" };
        if (url.endsWith("Requests")) return requests;
        return view;
    });
    vm.runInNewContext(isolatedMedia(), harness);
    await dom.listeners.get("requests-load:click")();
    assert.equal(dom.field("requests-summary").textContent, "25 requests waiting for approval (showing the oldest 2).");
    let items = dom.field("requests-list").children;
    assert.equal(dom.byClass(items[0], "rad-row-title")[0].textContent, "<b>The Matrix</b> (1999)");
    assert.equal(dom.byClass(items[0], "rad-pill")[0].textContent, "Movie");
    assert.equal(dom.byClass(items[0], "rad-row-detail")[0].textContent, "requested by Kid · 3 days old");
    assert.equal(dom.byClass(items[1], "rad-pill")[0].textContent, "Series · 4K");
    assert.equal(dom.byClass(items[1], "rad-row-detail")[0].textContent, "seasons 1, 2");
    assert.equal(dom.all(items[0], node => node.tagName === "BUTTON").length, 0, "no buttons while approve/decline are off");

    enabled = ["seerr-approve"];
    await dom.listeners.get("requests-load:click")();
    items = dom.field("requests-list").children;
    const approve = dom.all(items[0], node => node.tagName === "BUTTON");
    assert.deepEqual(approve.map(button => button.textContent), ["Approve"]);
    await approve[0].listeners.click();
    assert.deepEqual({ ...calls.filter(call => call.url.endsWith("Actions/Preview")).at(-1).payload }, { action: "seerr-approve", key: "seerr:41" });
    assert.match(dom.field("requests-summary").textContent, /^Sent: Approve this movie request in Seerr\. Check requests again/);
    previewStatus = 404;
    await approve[0].listeners.click();
    assert.match(dom.field("requests-summary").textContent, /no longer waiting for approval/);
    previewStatus = 0;
    requests = { status: "read", total: 0, requests: [] };
    await dom.listeners.get("requests-load:click")();
    assert.equal(dom.field("requests-summary").textContent, "No requests are waiting for approval.");
    requests = { status: "disabled", total: 0, requests: [] };
    await dom.listeners.get("requests-load:click")();
    assert.match(dom.field("requests-summary").textContent, /Enable Seerr/);

    enabled = ["arr-import"];
    await dom.listeners.get("downloads-load:click")();
    const [hashed, rowKeyed] = dom.field("downloads-list").children;
    const buttons = item => dom.all(item, node => node.tagName === "BUTTON");
    assert.deepEqual(buttons(hashed).map(button => button.textContent), ["Retry import"]);
    assert.equal(buttons(rowKeyed).length, 0);
    previewStatus = 422;
    await buttons(hashed)[0].listeners.click();
    assert.match(dom.field("downloads-summary").textContent, /never overrides a rejection/);
    for (const name of ["arr-import", "seerr-approve", "seerr-decline"]) assert.ok(html.includes('data-desk="action-' + name + '"'), name + " needs a settings checkbox");
});

test("Opening the Media Management tab loads everything once, and each part fails on its own", async () => {
    const dom = fakeDom();
    const calls = [];
    const harness = mediaHarness(dom, async url => {
        calls.push(url.replace("RemoteAdminDesk/MediaManagement/", ""));
        if (url.endsWith("/Status")) return statusView();
        if (url.endsWith("Actions/Settings")) return { enabled: [], available: [] };
        if (url.endsWith("/Pipeline")) throw Object.assign(new Error("HTTP 409"), { status: 409 });
        if (url.endsWith("/Requests")) return { status: "read", total: 0, requests: [] };
        if (url.endsWith("/LocalTools")) return { enabled: false, subtitleCoverage: { status: "disabled", statusCounts: {} }, helpers: [] };
        throw new Error("unexpected " + url);
    });
    vm.runInNewContext(isolatedMedia(), harness);
    await vm.runInNewContext("runPipeline('pipeline-summary', loadMediaTab)", harness);
    assert.deepEqual(calls, ["Status", "Actions/Settings", "Pipeline", "Actions/Settings", "Requests", "LocalTools"]);
    assert.equal(dom.field("pipeline-summary").textContent, "3 of 4 services working");
    assert.equal(dom.field("downloads-summary").textContent, "Enable Media Management with Sonarr or Radarr polling to check downloads.");
    assert.equal(dom.field("requests-summary").textContent, "No requests are waiting for approval.");
    assert.match(dom.field("coverage-summary").textContent, /^Local helper jobs are turned off/);

    // Without Seerr the Requests card says how to turn it on, without a read.
    calls.length = 0;
    const noSeerr = statusView();
    noSeerr.services = noSeerr.services.filter(service => service.id !== "seerr");
    harness.read = async url => { calls.push(url); if (url.endsWith("/Status")) return noSeerr; if (url.endsWith("Actions/Settings")) return { enabled: [], available: [] };
        if (url.endsWith("/Pipeline")) return pipelineView(); return { enabled: false, subtitleCoverage: { status: "disabled", statusCounts: {} }, helpers: [] }; };
    await vm.runInNewContext("runPipeline('pipeline-summary', loadMediaTab)", harness);
    assert.ok(!calls.some(url => url.endsWith("/Requests")));
    assert.equal(dom.field("requests-summary").textContent, "Enable Seerr in Integration settings to see requests.");
    assert.deepEqual(dom.field("pipeline-metrics").children.map(tile => tile.children[0].textContent), ["2/3", "2", "1", "—"]);
});

test("Media Management markup uses the dashboard's own building blocks", () => {
    const panel = html.slice(html.indexOf('id="rad-panel-pipeline"'), html.indexOf('id="rad-panel-settings"'));
    assert.ok(!/<button type="button"(?![^>]*emby-button)/.test(panel), "every Media Management button uses Jellyfin's raised style");
    assert.ok(!html.includes("rad-list"), "the unstyled rad-list class is gone");
    assert.match(panel, /class="rad-metrics rad-section-head"/);
    assert.match(html, /data-desk="overview-media" hidden/);
    const settings = html.slice(html.indexOf('data-desk="pipeline-config"'), html.indexOf('data-desk="actions-audit"'));
    assert.ok(!/<button type="(button|submit)">/.test(settings), "settings buttons use Jellyfin's raised style");
});

test("0.8.1.1 review fixes: Overview reuse and single flight, waiting tone, error wording, plurals", async () => {
    const dom = fakeDom();
    const calls = [];
    let pipelineFails = null;
    const fresh = () => ({ ...pipelineView(), generatedAt: new Date().toISOString() });
    let release;
    let gate = null;
    const harness = mediaHarness(dom, async url => {
        calls.push(url.replace("RemoteAdminDesk/MediaManagement/", ""));
        if (gate) await gate;
        if (url.endsWith("/Status")) return statusView();
        if (pipelineFails) throw Object.assign(new Error("HTTP " + pipelineFails), { status: pipelineFails });
        return fresh();
    });
    vm.runInNewContext(isolatedMedia(), harness);
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.deepEqual(calls, ["Status", "Pipeline"]);
    calls.length = 0;
    await vm.runInNewContext("loadMediaOverview(true)", harness);
    assert.deepEqual(calls, ["Status"], "the 60 s timer reuses a downloads view under five minutes old");
    calls.length = 0;
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.deepEqual(calls, ["Status", "Pipeline"], "an explicit refresh reads the downloads again");

    calls.length = 0;
    gate = new Promise(resolve => { release = resolve; });
    const first = vm.runInNewContext("loadMediaOverview()", harness);
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.deepEqual(calls, ["Status", "Pipeline"], "a second load while one runs starts nothing");
    release();
    await first;
    gate = null;

    pipelineFails = 409;
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.match(dom.field("overview-media-status").textContent, /· Downloads need Sonarr or Radarr$/);
    assert.equal(dom.field("overview-media-stages").children[0].textContent, "Enable Sonarr or Radarr to see downloads.");
    pipelineFails = 500;
    await vm.runInNewContext("loadMediaOverview()", harness);
    assert.match(dom.field("overview-media-status").textContent, /· Downloads could not be read right now$/);
    assert.equal(dom.field("overview-media-stages").children[0].textContent, "Downloads could not be read right now.");

    // A service waiting for its first check makes the tile amber, not red.
    const waiting = statusView();
    waiting.services = waiting.services.filter(service => service.id !== "bazarr");
    waiting.services.push({ id: "radarr", state: "waiting", latest: null });
    const tiles = vm.runInNewContext("mediaTiles(summarizeMedia(" + JSON.stringify(waiting) + ", null))", harness);
    assert.equal(tiles[0].value, "3/4");
    assert.equal(tiles[0].tone, "warning");
    const broken = vm.runInNewContext("mediaTiles(summarizeMedia(" + JSON.stringify(statusView()) + ", null))", harness);
    assert.equal(broken[0].tone, "critical");

    vm.runInNewContext("renderPipeline(" + JSON.stringify(statusView()) + ")", harness);
    assert.equal(dom.field("pipeline-jellyfin").textContent, "Jellyfin · 1 active stream · 0 transcodes · sampled");
    assert.match(html, /\.rad-service > summary \.rad-note::after \{ content: " · Details ▾"/, "collapsed cards show they can be opened");
});
