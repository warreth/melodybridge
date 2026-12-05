// Shared two-step install modal for the MelodyBridge and MelodyBrain sites.
// The page supplies one JSON config block; this file owns the behavior.

(function () {
    "use strict";

    var configNode = document.getElementById("install-config");
    if (!configNode) return;

    var config;
    try {
        config = JSON.parse(configNode.textContent || "{}");
    } catch (error) {
        return;
    }

    var esc = function (value) {
        return String(value == null ? "" : value).replace(/[&<>"']/g, function (char) {
            return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#039;" }[char];
        });
    };

    var baseUrl = config.baseUrl || (location.origin + "/");
    if (baseUrl.slice(-1) !== "/") baseUrl += "/";

    var state = {
        setup: config.defaultSetup === "fullStack" ? "fullStack" : "standalone",
        channel: config.defaultChannel === "beta" ? "beta" : "stable",
        step: 1,
        previewLoaded: false,
        lastFocus: null,
    };

    var backdrop = null;
    var modal = null;

    function choice() {
        return state.setup === "fullStack" ? config.fullStack : config.standalone;
    }

    function fileForSelection() {
        var entry = choice();
        var files = entry.files || {};
        return files[state.channel] || files.stable || "compose.yml";
    }

    function composeCommand() {
        return [
            "mkdir " + config.folder + " && cd " + config.folder,
            "wget " + baseUrl + fileForSelection() + " -O compose.yml",
            "docker compose up -d",
        ].join("\n");
    }

    function buildModal() {
        backdrop = document.createElement("div");
        backdrop.className = "install-modal-backdrop";
        backdrop.hidden = true;
        backdrop.innerHTML =
            '<div class="install-modal" role="dialog" aria-modal="true" aria-labelledby="install-title">' +
                '<div class="install-head">' +
                    '<div>' +
                        '<h2 id="install-title">Install with Docker</h2>' +
                        '<p>Two short steps. Nothing is installed until you run the command.</p>' +
                    '</div>' +
                    '<button class="install-close" type="button" aria-label="Close install dialog">Close</button>' +
                '</div>' +
                '<div class="install-body">' +
                    '<div class="install-step" data-install-step="1">' +
                        '<div class="install-choices" role="radiogroup" aria-label="Choose your setup">' +
                            '<label class="install-choice">' +
                                '<input type="radio" name="install-setup" value="standalone">' +
                                '<span class="install-choice-top"><span><h3>' + esc(config.standalone.title) + '</h3></span><span class="install-radio" aria-hidden="true"></span></span>' +
                                '<p>' + esc(config.standalone.description) + '</p>' +
                                '<span class="install-meta">' + esc(config.standalone.meta) + '</span>' +
                            '</label>' +
                            '<label class="install-choice">' +
                                '<input type="radio" name="install-setup" value="fullStack">' +
                                '<span class="install-choice-top"><span><h3>' + esc(config.fullStack.title) + '</h3></span><span class="install-radio" aria-hidden="true"></span></span>' +
                                '<span class="install-badge">' + esc(config.fullStack.badge || "Both apps") + '</span>' +
                                '<p>' + esc(config.fullStack.description) + '</p>' +
                                '<span class="install-meta">' + esc(config.fullStack.meta) + '</span>' +
                            '</label>' +
                        '</div>' +
                        '<div class="install-channel">' +
                            '<span>Release channel</span>' +
                            '<div class="install-segmented" role="radiogroup" aria-label="Release channel">' +
                                '<label><input type="radio" name="install-channel" value="stable">Stable</label>' +
                                '<label><input type="radio" name="install-channel" value="beta">Beta</label>' +
                            '</div>' +
                            (config.channelNote ? '<p class="install-channel-note">' + esc(config.channelNote) + '</p>' : "") +
                        '</div>' +
                        '<div class="install-actions">' +
                            '<span class="install-note">Docker or Podman. Files stay in local folders.</span>' +
                            '<button class="button primary" type="button" data-install-next>Continue</button>' +
                        '</div>' +
                    '</div>' +
                    '<div class="install-step" data-install-step="2" hidden>' +
                        '<div class="install-step2-head">' +
                            '<button class="install-back" type="button" data-install-back>&#8592; Change setup</button>' +
                            '<span class="install-pill" data-install-pill></span>' +
                        '</div>' +
                        '<ol class="install-steps">' +
                            '<li>' +
                                '<span class="install-step-number" aria-hidden="true">1</span>' +
                                '<div class="install-step-copy">' +
                                    '<h3>Download and start</h3>' +
                                    '<div class="install-terminal"><button class="install-copy" type="button" data-install-copy>Copy</button><pre><code data-install-command></code></pre></div>' +
                                    '<p class="install-note">Run this in an empty folder.</p>' +
                                '</div>' +
                            '</li>' +
                            '<li>' +
                                '<span class="install-step-number" aria-hidden="true">2</span>' +
                                '<div class="install-step-copy">' +
                                    '<h3>Open the app</h3>' +
                                    '<div class="install-urls" data-install-urls></div>' +
                                    '<p class="install-note">The compose file sets <code>TZ=Europe/Brussels</code>. Change it before the first start if you listen elsewhere.</p>' +
                                '</div>' +
                            '</li>' +
                            '<li>' +
                                '<span class="install-step-number" aria-hidden="true">3</span>' +
                                '<div class="install-step-copy">' +
                                    '<h3>Local folders</h3>' +
                                    '<p class="install-paths" data-install-paths></p>' +
                                    '<details class="install-preview" data-install-preview>' +
                                        '<summary>Preview compose.yml</summary>' +
                                        '<pre><code data-install-yaml>Loading...</code></pre>' +
                                    '</details>' +
                                '</div>' +
                            '</li>' +
                        '</ol>' +
                        '<p class="install-error" data-install-error hidden></p>' +
                        '<p class="install-note">Need help? The <a href="guide.html">guide</a> covers models, servers and upgrades.</p>' +
                    '</div>' +
                    '<span class="sr-only" data-install-status aria-live="polite"></span>' +
                '</div>' +
            '</div>';
        document.body.appendChild(backdrop);

        modal = backdrop.querySelector(".install-modal");
        backdrop.addEventListener("click", function (event) {
            if (event.target === backdrop) close();
        });
        backdrop.querySelector(".install-close").addEventListener("click", close);
        backdrop.querySelector("[data-install-next]").addEventListener("click", function () { showStep(2); });
        backdrop.querySelector("[data-install-back]").addEventListener("click", function () { showStep(1); });
        backdrop.querySelector("[data-install-copy]").addEventListener("click", copyCommand);
        backdrop.querySelectorAll('input[name="install-setup"]').forEach(function (input) {
            input.addEventListener("change", function () {
                state.setup = input.value;
                state.previewLoaded = false;
                renderStep2();
            });
        });
        backdrop.querySelectorAll('input[name="install-channel"]').forEach(function (input) {
            input.addEventListener("change", function () {
                state.channel = input.value;
                state.previewLoaded = false;
                renderStep2();
            });
        });
        backdrop.querySelector("[data-install-preview]").addEventListener("toggle", function (event) {
            if (event.target.open) loadPreview();
        });
        document.addEventListener("keydown", onKeydown);
        syncStep1();
    }

    function syncStep1() {
        if (!backdrop) return;
        var setup = backdrop.querySelector('input[name="install-setup"][value="' + state.setup + '"]');
        var channel = backdrop.querySelector('input[name="install-channel"][value="' + state.channel + '"]');
        if (setup) setup.checked = true;
        if (channel) channel.checked = true;
    }

    function showStep(step) {
        state.step = step;
        backdrop.querySelectorAll("[data-install-step]").forEach(function (panel) {
            panel.hidden = Number(panel.getAttribute("data-install-step")) !== step;
        });
        if (step === 2) {
            renderStep2();
            var next = backdrop.querySelector("[data-install-copy]");
            if (next) next.focus();
        } else {
            var first = backdrop.querySelector('input[name="install-setup"]');
            if (first) first.focus();
        }
    }

    function renderStep2() {
        if (!backdrop) return;
        var entry = choice();
        var pill = backdrop.querySelector("[data-install-pill]");
        if (pill) pill.textContent = entry.short + " · " + (state.channel === "beta" ? "Beta" : "Stable");
        var command = backdrop.querySelector("[data-install-command]");
        if (command) {
            command.innerHTML = composeCommand()
                .split("\n")
                .map(function (line) { return '<span class="prompt">$</span>' + esc(line); })
                .join("\n");
        }
        var urls = backdrop.querySelector("[data-install-urls]");
        if (urls) {
            urls.innerHTML = (entry.urls || []).map(function (url) {
                return '<a href="' + esc(url) + '" target="_blank" rel="noopener">' + esc(url) + '</a>';
            }).join("");
        }
        var paths = backdrop.querySelector("[data-install-paths]");
        if (paths) paths.textContent = entry.paths || "";
        var details = backdrop.querySelector("[data-install-preview]");
        if (details && !state.previewLoaded) {
            details.open = false;
            var yaml = backdrop.querySelector("[data-install-yaml]");
            if (yaml) yaml.textContent = "Open the preview to load the file.";
        }
        var error = backdrop.querySelector("[data-install-error]");
        if (error) {
            error.hidden = true;
            error.textContent = "";
        }
    }

    function loadPreview() {
        var yaml = backdrop.querySelector("[data-install-yaml]");
        if (!yaml || state.previewLoaded) return;
        var url = new URL(fileForSelection(), document.baseURI).href;
        yaml.textContent = "Loading...";
        fetch(url)
            .then(function (response) {
                if (!response.ok) throw new Error("HTTP " + response.status);
                return response.text();
            })
            .then(function (text) {
                yaml.textContent = text;
                state.previewLoaded = true;
            })
            .catch(function () {
                yaml.textContent = "Preview unavailable. Open " + fileForSelection() + " in a new tab.";
                var error = backdrop.querySelector("[data-install-error]");
                if (error) {
                    error.hidden = false;
                    error.innerHTML = 'The preview could not load. <a href="' + esc(url) + '" target="_blank" rel="noopener">Open the compose file</a>.';
                }
            });
    }

    function copyCommand() {
        var button = backdrop.querySelector("[data-install-copy]");
        var status = backdrop.querySelector("[data-install-status]");
        var text = composeCommand();
        var done = function (ok) {
            button.textContent = ok ? "Copied" : "Select the command";
            if (status) status.textContent = ok ? "Commands copied." : "Copy failed. Select the command instead.";
            window.setTimeout(function () { button.textContent = "Copy"; }, 1800);
        };
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(function () { done(true); }, function () {
                done(fallbackCopy(text));
            });
        } else {
            done(fallbackCopy(text));
        }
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

    function open() {
        if (!backdrop) buildModal();
        state.lastFocus = document.activeElement;
        state.step = 1;
        state.previewLoaded = false;
        syncStep1();
        showStep(1);
        backdrop.hidden = false;
        document.body.classList.add("install-open");
        var first = backdrop.querySelector('input[name="install-setup"]');
        if (first) first.focus();
    }

    function close() {
        if (!backdrop) return;
        backdrop.hidden = true;
        document.body.classList.remove("install-open");
        if (state.lastFocus && state.lastFocus.focus) state.lastFocus.focus();
    }

    function onKeydown(event) {
        if (!backdrop || backdrop.hidden) return;
        if (event.key === "Escape") {
            event.preventDefault();
            close();
            return;
        }
        if (event.key !== "Tab") return;
        var focusable = Array.prototype.slice.call(
            modal.querySelectorAll('button, [href], input, summary, [tabindex]:not([tabindex="-1"])')
        ).filter(function (element) {
            return !element.disabled && element.offsetParent !== null;
        });
        if (!focusable.length) return;
        var first = focusable[0];
        var last = focusable[focusable.length - 1];
        if (event.shiftKey && document.activeElement === first) {
            event.preventDefault();
            last.focus();
        } else if (!event.shiftKey && document.activeElement === last) {
            event.preventDefault();
            first.focus();
        }
    }

    document.querySelectorAll("[data-install-open]").forEach(function (button) {
        button.addEventListener("click", open);
    });
})();
