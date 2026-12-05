// Small helpers for the static site: terminal tabs and one copy button.
// No dependencies, no network calls.

(function () {
    "use strict";

    var tabs = Array.prototype.slice.call(document.querySelectorAll(".terminal-tab"));
    if (tabs.length) {
        var select = function (tab, focus) {
            tabs.forEach(function (other) {
                var selected = other === tab;
                other.setAttribute("aria-selected", selected ? "true" : "false");
                other.setAttribute("tabindex", selected ? "0" : "-1");
                var panel = document.getElementById(other.getAttribute("data-panel"));
                if (panel) panel.hidden = !selected;
            });
            if (focus) tab.focus();
        };

        tabs.forEach(function (tab, index) {
            tab.addEventListener("click", function () { select(tab, false); });
            tab.addEventListener("keydown", function (event) {
                var next = null;
                if (event.key === "ArrowRight") next = tabs[(index + 1) % tabs.length];
                else if (event.key === "ArrowLeft") next = tabs[(index - 1 + tabs.length) % tabs.length];
                else if (event.key === "Home") next = tabs[0];
                else if (event.key === "End") next = tabs[tabs.length - 1];
                if (next) {
                    event.preventDefault();
                    select(next, true);
                }
            });
        });
    }

    var copyButton = document.querySelector("[data-copy-button]");
    if (!copyButton) return;

    var status = document.getElementById("copy-status");
    var timer = null;

    function currentCommand() {
        var active = document.querySelector('.terminal-tab[aria-selected="true"]');
        var panel = active && document.getElementById(active.getAttribute("data-panel"));
        return panel ? panel.getAttribute("data-copy") || "" : "";
    }

    function fallbackCopy(text) {
        var area = document.createElement("textarea");
        area.value = text;
        area.setAttribute("readonly", "");
        area.style.position = "fixed";
        area.style.opacity = "0";
        document.body.appendChild(area);
        area.select();
        var copied = false;
        try { copied = document.execCommand("copy"); } catch (error) { copied = false; }
        document.body.removeChild(area);
        return copied;
    }

    function announce(message) {
        if (status) status.textContent = message;
    }

    copyButton.addEventListener("click", function () {
        var text = currentCommand();
        if (!text) return;

        var done = function (ok) {
            copyButton.textContent = ok ? "Copied" : "Select the command";
            announce(ok ? "Commands copied to the clipboard." : "Copy failed. Select the command instead.");
            if (timer) window.clearTimeout(timer);
            timer = window.setTimeout(function () {
                copyButton.textContent = "Copy";
            }, 1800);
        };

        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(function () { done(true); }, function () {
                done(fallbackCopy(text));
            });
        } else {
            done(fallbackCopy(text));
        }
    });
})();
