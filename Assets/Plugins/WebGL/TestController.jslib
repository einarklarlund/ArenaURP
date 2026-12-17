mergeInto(LibraryManager.library, {
  $ArenaTestEnsure: function () {
    if (typeof window === "undefined") return null;
    if (window.__arenaTest) return window.__arenaTest;

    var queue = [];
    var api = {
      queue: queue,
      send: function (cmd) {
        if (typeof cmd === "string" && cmd.length > 0) queue.push(cmd);
      },
      ready: function () { queue.push("ready"); },
      look: function (yaw, pitch) { queue.push("look " + Number(yaw) + " " + Number(pitch)); },
      move: function (x, y) { queue.push("move " + Number(x) + " " + Number(y)); },
      attack: function (held) { queue.push("attack " + (held ? "1" : "0")); },
      jump: function (held) { queue.push("jump " + (held ? "1" : "0")); },
      pickUpgrade: function (slot) { queue.push("pick " + Number(slot)); },
      clear: function () { queue.push("clear"); }
    };

    window.__arenaTest = api;
    return api;
  },

  ArenaTest_EnsureInit__deps: ["$ArenaTestEnsure"],
  ArenaTest_EnsureInit: function () {
    ArenaTestEnsure();
  },

  ArenaTest_PopCommand__deps: ["$ArenaTestEnsure"],
  ArenaTest_PopCommand: function () {
    var api = ArenaTestEnsure();
    if (!api || api.queue.length === 0) return 0;
    var cmd = api.queue.shift();
    var size = lengthBytesUTF8(cmd) + 1;
    var ptr = _malloc(size);
    stringToUTF8(cmd, ptr, size);
    return ptr;
  }
});
