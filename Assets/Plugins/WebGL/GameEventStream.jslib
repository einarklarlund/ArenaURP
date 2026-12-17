mergeInto(LibraryManager.library, {
  $ArenaEventsEnsure: function () {
    if (typeof window === "undefined") return null;
    if (window.__arenaEvents) return window.__arenaEvents;

    var LIFECYCLE_CAP = 4096;
    var PROJECTILE_CAP = 65536;
    var STRIDE = 8;

    var EVENT_TYPES = [
      "none",
      "match_state",
      "view_changed",
      "respawn_timer_started",
      "respawn_text_changed",
      "pawn_spawned",
      "pawn_died",
      "pawn_despawned",
      "trigger_hurt_entered",
      "pawn_damaged"
    ];

    var VIEW_NAMES = [
      "None",
      "MainMenuView",
      "LoadingView",
      "LobbyView",
      "PregameCountdownView",
      "FirstSpawnView",
      "MainView",
      "DeathView",
      "PostgameCountdownView",
      "PauseView",
      "SettingsView",
      "RoomBrowserView",
      "HostOptionsView",
      "DebugView",
      "CharacterSelectorView"
    ];

    var MATCH_STATES = ["Pregame", "PregameCountdown", "During", "PostgameCountdown", "Postgame"];
    var GAME_MODES = ["NuclearThrone", "DevilDaggers"];
    var RESPAWN_KINDS = ["SPAWNING", "RESPAWNING_IN", "PICK_UPGRADES"];

    var lifeI32 = new Int32Array(LIFECYCLE_CAP * STRIDE);
    var lifeF32 = new Float32Array(lifeI32.buffer);
    var projI32 = new Int32Array(PROJECTILE_CAP * STRIDE);
    var projF32 = new Float32Array(projI32.buffer);

    function decodeLifecycleSlot(seq) {
      var base = (seq % LIFECYCLE_CAP) * STRIDE;
      var tMs = lifeI32[base] >>> 0;
      var tick = lifeI32[base + 1] >>> 0;
      var header = lifeI32[base + 2] >>> 0;
      var typeId = (header >>> 24) & 0xFF;
      var flags = (header >>> 16) & 0xFF;
      var tickRate = (header >>> 8) & 0xFF;
      var sub = header & 0xFF;
      var p0 = lifeI32[base + 3];
      var p1 = lifeI32[base + 4];
      var p2 = lifeI32[base + 5];
      var p3 = lifeI32[base + 6];
      var p4 = lifeI32[base + 7];

      var evt = {
        seq: seq,
        tMs: tMs,
        tick: tick,
        tickRate: tickRate,
        isServer: (flags & 1) !== 0,
        isClient: (flags & 2) !== 0,
        isOwner: (flags & 4) !== 0,
        type: EVENT_TYPES[typeId] || ("unknown_" + typeId),
        sub: sub
      };

      if (typeId === 1) {
        evt.state = MATCH_STATES[p0] || String(p0);
        evt.mode = GAME_MODES[p1] || String(p1);
      } else if (typeId === 2) {
        evt.from = VIEW_NAMES[p0] || String(p0);
        evt.to = VIEW_NAMES[p1] || String(p1);
      } else if (typeId === 3) {
        evt.side = sub === 1 ? "server" : "client";
        evt.endTimeMs = p0;
        evt.remainingMs = p1;
        evt.respawnTimeMs = p2;
      } else if (typeId === 4) {
        evt.kind = RESPAWN_KINDS[p0] || String(p0);
        evt.remainingMs = p1;
        evt.picks = p2;
      } else if (typeId === 5) {
        evt.side = sub === 1 ? "server" : "client";
        evt.objectId = p0;
        evt.health = p1;
        evt.pos = [lifeF32[base + 5], lifeF32[base + 6], lifeF32[base + 7]];
      } else if (typeId === 6) {
        evt.side = sub === 1 ? "server" : "client";
        evt.objectId = p0;
        evt.detail = p1;
        evt.pos = [lifeF32[base + 5], lifeF32[base + 6], lifeF32[base + 7]];
      } else if (typeId === 7) {
        evt.objectId = p0;
        evt.health = p1;
        evt.pos = [lifeF32[base + 5], lifeF32[base + 6], lifeF32[base + 7]];
      } else if (typeId === 8) {
        evt.pawnId = p0;
        evt.damage = p1;
        evt.healthBefore = sub;
        evt.pos = [lifeF32[base + 5], lifeF32[base + 6], lifeF32[base + 7]];
      } else if (typeId === 9) {
        evt.side = sub === 1 ? "server" : "client";
        evt.objectId = p0;
        evt.amount = (p1 >>> 16) & 0xFFFF;
        evt.prevHealth = (p1 >>> 8) & 0xFF;
        evt.nextHealth = p1 & 0xFF;
        evt.pos = [lifeF32[base + 5], lifeF32[base + 6], lifeF32[base + 7]];
      } else {
        evt.p = [p0, p1, p2, p3, p4];
      }

      return evt;
    }

    function decodeProjectileSlot(seq) {
      var base = (seq % PROJECTILE_CAP) * STRIDE;
      var startMs = projI32[base] >>> 0;
      var idAndDur = projI32[base + 1] >>> 0;
      var objectId = (idAndDur >>> 16) & 0xFFFF;
      var durationMs = idAndDur & 0xFFFF;
      return {
        seq: seq,
        objectId: objectId,
        startMs: startMs,
        durationMs: durationMs,
        endMs: startMs + durationMs,
        spawnPos: [projF32[base + 2], projF32[base + 3], projF32[base + 4]],
        endPos: [projF32[base + 5], projF32[base + 6], projF32[base + 7]]
      };
    }

    var api = {
      lifecycle: { capacity: LIFECYCLE_CAP, stride: STRIDE, total: 0, buffer: lifeI32 },
      projectiles: { capacity: PROJECTILE_CAP, stride: STRIDE, total: 0, buffer: projI32 },
      listeners: [],

      readLifecycle: function (afterSeq) {
        var after = typeof afterSeq === "number" ? afterSeq : -1;
        var total = api.lifecycle.total;
        var oldest = total > LIFECYCLE_CAP ? total - LIFECYCLE_CAP : 0;
        var start = after + 1 > oldest ? after + 1 : oldest;
        var out = [];
        for (var i = start; i < total; i++) out.push(decodeLifecycleSlot(i));
        return out;
      },

      readProjectiles: function (afterSeq) {
        var after = typeof afterSeq === "number" ? afterSeq : -1;
        var total = api.projectiles.total;
        var oldest = total > PROJECTILE_CAP ? total - PROJECTILE_CAP : 0;
        var start = after + 1 > oldest ? after + 1 : oldest;
        var out = [];
        for (var i = start; i < total; i++) out.push(decodeProjectileSlot(i));
        return out;
      },

      clear: function () {
        api.lifecycle.total = 0;
        api.projectiles.total = 0;
      }
    };

    window.__arenaEvents = api;
    return api;
  },

  Arena_PushLifecycleEvent__deps: ["$ArenaEventsEnsure"],
  Arena_PushLifecycleEvent: function (timeMs, tick, header, p0, p1, p2, p3, p4) {
    var api = ArenaEventsEnsure();
    if (!api) return;
    var seq = api.lifecycle.total;
    var base = (seq % api.lifecycle.capacity) * 8;
    var buf = api.lifecycle.buffer;
    buf[base] = timeMs;
    buf[base + 1] = tick;
    buf[base + 2] = header;
    buf[base + 3] = p0;
    buf[base + 4] = p1;
    buf[base + 5] = p2;
    buf[base + 6] = p3;
    buf[base + 7] = p4;
    api.lifecycle.total = seq + 1;

    var listeners = api.listeners;
    for (var i = 0; i < listeners.length; i++) {
      try { listeners[i]("lifecycle", seq); } catch (e) {}
    }
  },

  Arena_PushProjectileRecord__deps: ["$ArenaEventsEnsure"],
  Arena_PushProjectileRecord: function (startMs, objectIdAndDuration, sx, sy, sz, ex, ey, ez) {
    var api = ArenaEventsEnsure();
    if (!api) return;
    var seq = api.projectiles.total;
    var base = (seq % api.projectiles.capacity) * 8;
    var buf = api.projectiles.buffer;
    buf[base] = startMs;
    buf[base + 1] = objectIdAndDuration;
    buf[base + 2] = sx;
    buf[base + 3] = sy;
    buf[base + 4] = sz;
    buf[base + 5] = ex;
    buf[base + 6] = ey;
    buf[base + 7] = ez;
    api.projectiles.total = seq + 1;

    var listeners = api.listeners;
    for (var i = 0; i < listeners.length; i++) {
      try { listeners[i]("projectiles", seq); } catch (e) {}
    }
  },

  Arena_ClearGameEvents__deps: ["$ArenaEventsEnsure"],
  Arena_ClearGameEvents: function () {
    var api = ArenaEventsEnsure();
    if (api) api.clear();
  }
});
