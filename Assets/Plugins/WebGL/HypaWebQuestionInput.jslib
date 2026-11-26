mergeInto(LibraryManager.library, {
  HypaWebQuestionInput_Show: function (gameObjectPtr, placeholderPtr) {
    var goName = UTF8ToString(gameObjectPtr);
    var placeholder = UTF8ToString(placeholderPtr) || "Ask the storyteller…";
    var id = "hypa-web-question-overlay";

    var existing = document.getElementById(id);
    if (existing && existing.parentNode) {
      existing.parentNode.removeChild(existing);
    }

    var wrap = document.createElement("div");
    wrap.id = id;
    wrap.style.position = "fixed";
    wrap.style.left = "50%";
    wrap.style.bottom = "28px";
    wrap.style.transform = "translateX(-50%)";
    wrap.style.zIndex = "9999";
    wrap.style.display = "flex";
    wrap.style.alignItems = "center";
    wrap.style.gap = "10px";
    wrap.style.width = "min(540px, calc(100vw - 32px))";
    wrap.style.padding = "10px 12px 10px 16px";
    wrap.style.borderRadius = "999px";
    wrap.style.background = "rgba(18, 13, 10, 0.84)";
    wrap.style.backdropFilter = "blur(14px)";
    wrap.style.webkitBackdropFilter = "blur(14px)";
    wrap.style.border = "1px solid rgba(244, 162, 89, 0.38)";
    wrap.style.boxShadow = "0 14px 40px rgba(0, 0, 0, 0.55), 0 0 24px rgba(244, 162, 89, 0.16)";
    wrap.style.fontFamily = "system-ui, -apple-system, Segoe UI, Roboto, sans-serif";

    var input = document.createElement("input");
    input.type = "text";
    input.placeholder = placeholder;
    input.autocomplete = "off";
    input.spellcheck = true;
    input.style.flex = "1";
    input.style.minWidth = "0";
    input.style.border = "none";
    input.style.outline = "none";
    input.style.background = "transparent";
    input.style.color = "#FAF3E8";
    input.style.fontSize = "15px";
    input.style.lineHeight = "1.4";

    var btn = document.createElement("button");
    btn.type = "button";
    btn.textContent = "Send";
    btn.style.flex = "0 0 auto";
    btn.style.border = "none";
    btn.style.borderRadius = "999px";
    btn.style.padding = "9px 18px";
    btn.style.cursor = "pointer";
    btn.style.fontSize = "14px";
    btn.style.fontWeight = "600";
    btn.style.color = "#1B120C";
    btn.style.background = "linear-gradient(135deg, #F6B26B 0%, #E07A3F 100%)";
    btn.style.boxShadow = "0 4px 14px rgba(224, 122, 63, 0.35)";

    function closeOverlay() {
      if (wrap.parentNode) {
        wrap.parentNode.removeChild(wrap);
      }
    }

    function submit() {
      var text = (input.value || "").trim();
      if (!text) return;
      closeOverlay();
      if (typeof SendMessage === "function") {
        SendMessage(goName, "OnWebQuestionSubmitted", text);
      }
    }

    function cancel() {
      closeOverlay();
      if (typeof SendMessage === "function") {
        SendMessage(goName, "OnWebQuestionCancelled", "");
      }
    }

    btn.addEventListener("click", function (e) {
      e.preventDefault();
      e.stopPropagation();
      submit();
    });

    input.addEventListener("keydown", function (e) {
      e.stopPropagation();
      if (e.key === "Enter") {
        e.preventDefault();
        submit();
      } else if (e.key === "Escape") {
        e.preventDefault();
        cancel();
      }
    });

    input.addEventListener("keyup", function (e) {
      e.stopPropagation();
    });

    wrap.appendChild(input);
    wrap.appendChild(btn);
    document.body.appendChild(wrap);

    setTimeout(function () {
      input.focus();
    }, 0);
  },

  HypaWebQuestionInput_Hide: function () {
    var existing = document.getElementById("hypa-web-question-overlay");
    if (existing && existing.parentNode) {
      existing.parentNode.removeChild(existing);
    }
  }
});
