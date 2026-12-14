mergeInto(LibraryManager.library, {
  Arena_GetLocationHash: function () {
    var hash = (typeof window !== "undefined" && window.location && window.location.hash) ? window.location.hash : "";
    if (!hash) return 0;
    var size = lengthBytesUTF8(hash) + 1;
    var ptr = _malloc(size);
    stringToUTF8(hash, ptr, size);
    return ptr;
  }
});
