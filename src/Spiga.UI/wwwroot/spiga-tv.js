// SPIGA Suivi Production, Écran TV (.tv-fit, TvLayout / KioskScreen): the
// slide fills the wall screen. The view is a 1920 px canvas zoomed to the
// screen; each block (header, tiles, tables, charts) gets a share of the
// height and its text is raised (--k, spiga-tv.css) until the block fills
// it. A slide too full at the smallest sizes is shown in steps: the same
// blocks, in the same order, each step filling the screen (next(), called
// by the rotation of ClassicDashboard).
window.spigaTvFit = (function () {
    "use strict";
    var W = 1920, H = 1080, GAP = 8, KMIN = 0.55, KMAX = 2.6, CHART = 340, DENSE = 560;
    var shown = null, steps = [], step = 0, queued = 0, busy = false;

    // Boxes whose content must not run out of their width.
    var BOXES = ".card, .tbl-wrap, .kv, .kpi > .l, .kpi > .s, .dk-mstats > div > *, .dk-title, .dk-mhead, .dk-mstats > div, .dk-stile, .dk-sgroup-head, .dk-pstates, .dk-status-head, p, h2, h3";

    function view() { return document.querySelector(".tv-view.tv-fit"); }

    function tooBig(el, cap) {
        if (el.offsetHeight > cap + 1) return true;
        var list = [el].concat(Array.prototype.slice.call(el.querySelectorAll(BOXES)));
        for (var i = 0; i < list.length; i++) {
            var e = list[i];
            if (e.clientWidth > 0 && e.scrollWidth > e.clientWidth + (e.querySelector(".rs-banner") ? 12 : 1) && !e.closest(".dk-ticker, .chart")) return true;
        }
        return false;
    }

    function rowsOfCharts(el) {
        var cards = Array.prototype.slice.call(el.children);
        if (el.classList.contains("three") || cards.length <= 2) return [cards];
        var rows = [];
        for (var i = 0; i < cards.length; i += 2) rows.push(cards.slice(i, i + 2));
        return rows;
    }

    // What a slide can be cut into: its blocks, and the rows of a chart grid.
    function atomsOf(slide) {
        var atoms = [];
        Array.prototype.forEach.call(slide.children, function (el) {
            if (el.classList.contains("dk-charts"))
                rowsOfCharts(el).forEach(function (cards) { atoms.push({ el: el, cards: cards, chart: true }); });
            else
                atoms.push({ el: el, chart: false });
        });
        return atoms;
    }

    // A chart of many days or hours: its numbers need more height.
    function dense(a) {
        return a.cards.some(function (c) {
            var plot = c.querySelector(".chart-plot"), s = plot && plot.__spSpec;
            return !!s && s.series.filter(function (x) { return x.kind === "line" || x.kind === "points" || x.kind === "area"; }).length > 1
                && s.series.some(function (x) { return x.data.length > 6; });
        });
    }

    function reset(slide) {
        Array.prototype.forEach.call(slide.querySelectorAll("[data-tv-off]"), function (e) { e.removeAttribute("data-tv-off"); });
        Array.prototype.forEach.call(slide.children, function (e) { e.style.height = ""; e.style.removeProperty("--k"); e.style.removeProperty("--k2"); });
    }

    function total(atoms) {
        return atoms.reduce(function (s, a) { return s + a.h; }, 0) + GAP * Math.max(0, atoms.length - 1);
    }

    // The fewest steps that fit (a hair over counts: the text gives it back);
    // among them, the one leaving the least to fill on a step without a
    // chart (a chart takes any height, text does not). The header is never
    // alone.
    // A block marked tv-break starts a step of its own (Vue d'ensemble: the
    // machines, then the teams): the same layout on every line, whatever
    // would have fitted. Each part is then cut as usual if still too full.
    function cut(atoms, avail) {
        var groups = [[]];
        atoms.forEach(function (a) {
            if (a.el.classList.contains("tv-break") && groups[groups.length - 1].length) groups.push([]);
            groups[groups.length - 1].push(a);
        });
        return groups.reduce(function (all, g, i) { return all.concat(cutPart(g, avail, i === 0)); }, []);
    }

    function cutPart(atoms, avail, headed) {
        var max = avail * 1.05;
        if (atoms.length < 2 || total(atoms) <= max) return [atoms];
        var best = null;
        function cost(part) {
            var h = total(part);
            if (h > max) return 10000 + h;
            var slack = (avail - h) / avail;
            return part.some(function (a) { return a.chart; }) ? slack * slack * 0.25 : slack * slack;
        }
        function go(from, parts, sum) {
            if (from === atoms.length) {
                var score = sum + parts.length * 100;
                if (!best || score < best.score) best = { parts: parts, score: score };
                return;
            }
            if (parts.length === 4) return;
            for (var to = from + 1; to <= atoms.length; to++) {
                if (headed && from === 0 && to === 1) continue;
                var part = atoms.slice(from, to);
                go(to, parts.concat([part]), sum + cost(part));
            }
        }
        go(0, [], 0);
        return best ? best.parts : [atoms];
    }

    // The figures count up (spiga.js): measured at the value they go to.
    function settle(slide) {
        Array.prototype.forEach.call(slide.querySelectorAll(".kpi .v"), function (e) {
            var n = e.firstChild;
            if (e.__spTarget && n && n.nodeType === 3 && e.childNodes.length === 1 && n.nodeValue !== e.__spTarget) n.nodeValue = e.__spTarget;
        });
    }

    // A figure is never cut from its unit ("92 %", "D 88 %"): hard spaces.
    function glue(slide) {
        var walk = document.createTreeWalker(slide, NodeFilter.SHOW_TEXT), n;
        while ((n = walk.nextNode())) {
            if (n.parentElement.closest(".chart, .kpi .v, .dk-ticker")) continue;
            var t = n.nodeValue
                .replace(/(\d) (?=(?:%|kg|g|t|h|min|pt|sacs)(?![\w\u00C0-\u00FF\/]))/g, "$1\u00A0")
                .replace(/(min|h) (?=\d)/g, "$1\u00A0")
                .replace(/(^|[\s\u00B7])([DPQ]) (?=[\dN])/g, "$1$2\u00A0")
                .replace(/(\S) \u00B7 /g, "$1\u00A0\u00B7 ");
            if (n.parentElement.matches(".s.parts > span")) t = t.replace(/^\u00B7\s*/, "");
            if (t !== n.nodeValue) n.nodeValue = t;
        }
    }

    function scale(el, cap) {
        el.style.removeProperty("--k2");
        function at(k) { el.style.setProperty("--k", k.toFixed(3)); return !tooBig(el, cap); }
        var lo = KMIN, hi = KMAX;
        for (var i = 0; i < 8; i++) {
            var mid = (lo + hi) / 2;
            if (at(mid)) lo = mid; else hi = mid;
        }
        at(lo);
        // Figure tiles held by the width of their figure: what is around it grows.
        if (el.classList.contains("dk-kpis")) {
            var at2 = function (k) { el.style.setProperty("--k2", k.toFixed(3)); return !tooBig(el, cap); };
            lo = 1; hi = 2.2;
            for (i = 0; i < 7; i++) {
                mid = (lo + hi) / 2;
                if (at2(mid)) lo = mid; else hi = mid;
            }
            at2(lo);
        }
        return lo;
    }

    function weight(a, hasOther) {
        if (a.chart) return 1.5 * a.h;
        return a.el.matches(".dk-head:not(:only-child), .dk-status-head") && hasOther ? 0.35 * a.h : a.h;
    }

    function apply(slide, part, avail) {
        var used = part.map(function (a) { return a.el; });
        Array.prototype.forEach.call(slide.children, function (el) {
            if (used.indexOf(el) < 0) { el.setAttribute("data-tv-off", ""); return; }
            if (!el.classList.contains("dk-charts")) return;
            var keep = [];
            part.forEach(function (a) { if (a.el === el) keep = keep.concat(a.cards); });
            Array.prototype.forEach.call(el.children, function (c) { if (keep.indexOf(c) < 0) c.setAttribute("data-tv-off", ""); });
        });
        // The chart rows of one grid are one block on the screen.
        var blocks = [];
        part.forEach(function (a) {
            var last = blocks[blocks.length - 1];
            if (last && last.el === a.el) { last.h += a.h + GAP; last.rows++; }
            else blocks.push({ el: a.el, chart: a.chart, h: a.h, rows: 1 });
        });
        var room = avail - GAP * (blocks.length - 1);
        var free = room - blocks.reduce(function (s, b) { return s + b.h; }, 0);
        var weights = blocks.map(function (b) { return weight(b, blocks.length > 1); });
        var sum = weights.reduce(function (s, w) { return s + w; }, 0) || 1;
        blocks.forEach(function (b, i) { b.cap = Math.max(120, b.h + free * (free >= 0 ? weights[i] / sum : b.h / (room - free))); });
        // Text blocks as large as their share; what their width does not let
        // them use goes to the next ones, then to the charts.
        var left = room, rest = sum;
        blocks.forEach(function (b, i) {
            if (b.chart) { b.take = b.cap; return; }
            scale(b.el, b.cap);
            b.take = b.el.offsetHeight;
        });
        left = room - blocks.reduce(function (s, b) { return s + b.take; }, 0);
        var sinks = blocks.filter(function (b) { return b.chart; });
        if (sinks.length === 0) {
            sinks = blocks.filter(function (b) { return !b.el.matches(".dk-head, .dk-status-head"); });
            if (sinks.length === 0) sinks = blocks;
            // Room left by the blocks held by their width: tried by the others.
            sinks.forEach(function (b, i) {
                var cap = b.take + left * (1 / (sinks.length - i));
                var before = b.take;
                scale(b.el, cap);
                b.take = Math.max(before, b.el.offsetHeight);
                left -= b.take - before;
            });
        }
        var share = sinks.reduce(function (s, b) { return s + b.take; }, 0) || 1;
        sinks.forEach(function (b) { b.take += left * b.take / share; });
        blocks.forEach(function (b) { b.el.style.height = Math.floor(b.take) + "px"; });
    }

    // The TV is always light, whatever the theme of the account. Set on the
    // root itself, not only with :has() in the styles: a TV's own browser may
    // be too old for it. Leaving the TV gives the account its theme back.
    function light(v) {
        var root = v ? v.closest(".spiga-root") : document.querySelector(".spiga-root.spiga-tv-root");
        if (!root) return;
        if (!v) {
            root.classList.remove("spiga-tv-root");
            document.documentElement.style.colorScheme = "";
            if (root.__spTheme) root.setAttribute("data-theme", root.__spTheme);
            root.__spTheme = null;
            return;
        }
        root.classList.add("spiga-tv-root");
        document.documentElement.style.colorScheme = "only light"; // nor a browser's own dark mode
        var theme = root.getAttribute("data-theme");
        if (theme !== "light") {
            root.__spTheme = theme;
            root.setAttribute("data-theme", "light");
        }
    }

    function fit() {
        var v = view();
        light(v);
        if (!v) {
            // The kiosk went to Historique or Arrêts: at the screen's own size.
            var plain = document.querySelector(".tv-view");
            if (plain && plain.style.zoom) { plain.style.zoom = ""; plain.style.width = ""; plain.style.height = ""; }
            shown = null;
            return;
        }
        var z = Math.min(window.innerWidth / W, window.innerHeight / H);
        v.style.zoom = z.toFixed(4);
        v.style.width = (window.innerWidth / z) + "px";
        v.style.height = (window.innerHeight / z) + "px";
        var slide = v.querySelector(".dk-slide");
        if (!slide) { shown = null; return; }
        if (slide !== shown) { shown = slide; step = 0; }
        busy = true;
        reset(slide);
        // The document slide: its page fills the slide (spiga-tv.css), no steps.
        if (Array.prototype.some.call(slide.children, function (e) { return e.classList.contains("dk-doc"); })) {
            steps = [];
            step = 0;
            slide.setAttribute("data-tv-step", "");
            var docTitle = v.querySelector(".tv-title");
            if (docTitle) docTitle.removeAttribute("data-step");
            busy = false;
            return;
        }
        settle(slide);
        glue(slide);
        var avail = slide.clientHeight;
        var atoms = atomsOf(slide).filter(function (a) { return a.el.offsetHeight > 0; });
        atoms.forEach(function (a) { a.h = a.chart ? (dense(a) ? DENSE : CHART) : a.el.offsetHeight; });
        steps = cut(atoms, avail);
        if (step >= steps.length) step = 0;
        if (steps.length && steps[step].length) apply(slide, steps[step], avail);
        slide.setAttribute("data-tv-step", steps.length > 1 ? (step + 1) + "/" + steps.length : "");
        var title = v.querySelector(".tv-title");
        if (title) {
            if (steps.length > 1) title.setAttribute("data-step", (step + 1) + " / " + steps.length);
            else title.removeAttribute("data-step");
        }
        busy = false;
    }

    function queue() {
        if (queued) return;
        queued = requestAnimationFrame(function () { queued = 0; fit(); });
    }

    // An element added or removed (a block, a stop banner, a row), not a
    // text that changed: "10 min" -> "11 min" or a figure read again keeps
    // the layout; fitting the whole slide again for it made it jump.
    function grew(r) {
        if (r.type !== "childList") return false;
        function el(list) { for (var i = 0; i < list.length; i++) if (list[i].nodeType === 1) return true; return false; }
        return el(r.addedNodes) || el(r.removedNodes);
    }

    // Text of the slide when it was last fitted for being too full: fitted
    // again for that only once per content, never back and forth.
    var forced = null;

    function start() {
        // New blocks of the slide; not the charts' own drawing nor the
        // figures counting up, nor a text changed in place.
        new MutationObserver(function (records) {
            // A new slide: fitted before it is painted.
            var v = view(), slide = v && v.querySelector(".dk-slide");
            if (slide && slide !== shown) { forced = null; fit(); return; }
            for (var i = 0; i < records.length; i++) {
                var t = records[i].target.nodeType === 1 ? records[i].target : records[i].target.parentElement;
                if (t && grew(records[i]) && !t.closest(".chart-plot, .kpi .v, .tv-bar, .dk-timer, .tv-paused")) { queue(); return; }
            }
        }).observe(document.body, { childList: true, subtree: true });
        // The account's theme written again (Blazor): light again.
        new MutationObserver(function () { var v = view(); if (v) light(v); })
            .observe(document.body, { subtree: true, attributes: true, attributeFilter: ["data-theme"] });
        window.addEventListener("resize", queue);
        // A figure that grew (data read again) without a new block: fitted
        // again once for that content, so a layout that stays a hair too
        // full doesn't flip between two sizes every 2 s.
        setInterval(function () {
            var v = view(), s = v && v.querySelector(".dk-slide");
            if (!s) return;
            if (s !== shown) { queue(); return; }
            // A new text keeps its figures with their units, as at the fit.
            glue(s);
            var full = s.scrollHeight > s.clientHeight + 2 || Array.prototype.some.call(s.querySelectorAll(".dk-kpis .kpi .kv"), function (e) {
                return e.scrollWidth > e.clientWidth + 2;
            });
            if (!full) return;
            var text = s.textContent;
            if (text === forced) return;
            forced = text;
            queue();
        }, 2000);
        if (document.fonts && document.fonts.ready) document.fonts.ready.then(queue);
        // Photos have their size only once loaded.
        document.addEventListener("load", function (e) { if (e.target.tagName === "IMG" && e.target.closest(".dk-slide")) queue(); }, true);
        queue();
    }

    return {
        start: start,
        refit: function () { if (shown) queue(); },
        // The next step of the slide shown; false when it was the last one,
        // which stays until the next slide is read (the first step must not
        // come back meanwhile). alone: the deck's only slide, shown again.
        // The step before (remote control ▲): false on the first one.
        prev: function () {
            if (!view() || steps.length < 2 || step === 0) return false;
            step--;
            fit();
            return true;
        },
        next: function (alone) {
            if (!view() || steps.length < 2 || step + 1 >= steps.length) {
                if (alone && step !== 0) { step = 0; queue(); }
                return false;
            }
            step++;
            fit();
            return true;
        }
    };
})();

// Écran TV, remote control (Google TV, Android TV: the D-pad and media keys
// come to the page as keys): ◀ ▶ slide before / after, OK or ⏯ pause and
// resume, ▲ ▼ step before / after of a slide shown in steps. Only on the
// TV view (.tv-fit), never while a form field or the slide list is open.
window.spigaTvKeys = (function () {
    "use strict";
    var target = null;
    // key, then keyCode for the TV browsers that only give that.
    var KEYS = {
        ArrowRight: "next", MediaTrackNext: "next", MediaFastForward: "next", PageDown: "next",
        ArrowLeft: "prev", MediaTrackPrevious: "prev", MediaRewind: "prev", PageUp: "prev",
        Enter: "pause", " ": "pause", MediaPlayPause: "pause", MediaPlay: "play", MediaPause: "hold", Pause: "hold",
        ArrowDown: "step-next", ArrowUp: "step-prev"
    };
    var CODES = { 39: "next", 176: "next", 417: "next", 34: "next", 37: "prev", 177: "prev", 412: "prev", 33: "prev",
        13: "pause", 32: "pause", 179: "pause", 85: "pause", 415: "play", 126: "play", 19: "hold", 127: "hold", 40: "step-next", 38: "step-prev" };

    function onKey(e) {
        if (!target || e.altKey || e.ctrlKey || e.metaKey) return;
        if (!document.querySelector(".tv-view.tv-fit")) return;
        var a = document.activeElement;
        if (a && (a.tagName === "INPUT" || a.tagName === "TEXTAREA" || a.tagName === "SELECT" || a.isContentEditable)) return;
        if (document.querySelector(".sp-pick, .emp-box, .chart-modal, dialog[open]")) return;
        var action = KEYS[e.key] || CODES[e.keyCode];
        if (!action) return;
        // The kiosk has buttons and links: Enter and Space press the one
        // reached with the Tab key.
        if (action === "pause" && a && a.matches(".kiosk button, .kiosk a") && a.matches(":focus-visible")) return;
        e.preventDefault();
        e.stopPropagation();
        if (a && a !== document.body && a.blur) a.blur();
        if (action === "step-next" || action === "step-prev") {
            var moved = window.spigaTvFit && (action === "step-next" ? window.spigaTvFit.next(false) : window.spigaTvFit.prev());
            if (moved) target.invokeMethodAsync("TvKey", "step").catch(function () { });
            return;
        }
        target.invokeMethodAsync("TvKey", action).catch(function () { });
    }

    return {
        attach: function (ref) {
            if (!target) document.addEventListener("keydown", onKey, true);
            target = ref;
        },
        detach: function () {
            document.removeEventListener("keydown", onKey, true);
            target = null;
        }
    };
})();
