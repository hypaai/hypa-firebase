// Phone or tablet browser: a coarse pointer (a finger) and a short viewport side of a tablet or smaller.
// A desktop window, even a narrow one, has a fine pointer, so its controls stay the headset size.
mergeInto(LibraryManager.library, {
  HypaPhoneViewport: function () {
    try {
      var w = window.innerWidth || 0;
      var h = window.innerHeight || 0;
      var shortSide = Math.min(w, h);
      if (shortSide <= 0 || shortSide > 1040) return 0;
      var q = window.matchMedia;
      if (!q) return 0;
      var finger = q("(pointer: coarse)").matches || q("(hover: none)").matches;
      return finger ? 1 : 0;
    } catch (e) {
      return 0;
    }
  },
});
