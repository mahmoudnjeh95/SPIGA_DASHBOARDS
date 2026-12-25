// SPIGA Suivi Production: every chart of the web screens (SpigaChart),
// drawn by ECharts (lib/echarts, shipped with the site: no internet needed).
// SpigaChart sends a small spec, its series already filtered and its values
// already formatted in C#; this builds the ECharts option from it with the
// colours of the current theme, and draws it again when the theme changes.
window.spigaChart = (function () {
    "use strict";
    var live = new Set();

    function color(el, value) {
        if (!value || value.indexOf("var(") !== 0) return value;
        var name = value.slice(4, -1).split(",")[0].trim();
        return getComputedStyle(el).getPropertyValue(name).trim() || "#3987E5";
    }
    var ESC = { "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;" };
    function esc(s) { return String(s).replace(/[&<>"]/g, function (c) { return ESC[c]; }); }
    // A colour with this opacity (hex or rgb).
    function fade(c, a) {
        var m = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})/i.exec(c);
        if (m) return "rgba(" + parseInt(m[1], 16) + "," + parseInt(m[2], 16) + "," + parseInt(m[3], 16) + "," + a + ")";
        m = /rgba?\(([^,]+),([^,]+),([^,)]+)/.exec(c);
        return m ? "rgba(" + m[1] + "," + m[2] + "," + m[3] + "," + a + ")" : c;
    }
    function two(n) { return (n < 10 ? "0" : "") + n; }
    function timeText(ms, withDay) {
        var d = new Date(ms);
        var hm = two(d.getUTCHours()) + ":" + two(d.getUTCMinutes());
        return withDay ? two(d.getUTCDate()) + "/" + two(d.getUTCMonth() + 1) + " " + hm : hm;
    }

    // The names under the axis: every one of them, on one line when they fit,
    // on several when their words do, else slanted; only a crowd (a month of
    // hours) leaves some out.
    function axisNames(cats, slot, c, height) {
        var longest = 0, word = 0;
        cats.forEach(function (t) {
            longest = Math.max(longest, Math.min(22, t.length));
            t.split(/[ \u00A0]/).forEach(function (p) { word = Math.max(word, p.length); });
        });
        var label = {
            color: c, fontWeight: 600, fontSize: 12, interval: 0, hideOverlap: false, rotate: 0,
            formatter: function (t) { return t.length > 22 ? t.slice(0, 21) + "…" : t; }
        };
        if (longest * 6.9 <= slot) return label;
        if (word * 6.9 <= slot - 4 && longest * 6.9 <= slot * 2.6)
            return Object.assign(label, { width: slot - 4, overflow: "break", lineHeight: 14, formatter: undefined });
        if (slot < 15) return Object.assign(label, { interval: "auto", hideOverlap: true });
        // Slanted names take height from the bars: at most about a quarter of
        // the chart (the whole name is in the tooltip and the enlarged view).
        var most = Math.max(10, Math.min(22, Math.floor(height * .24 / 3.8)));
        return Object.assign(label, { rotate: 35, most: most, formatter: function (t) { return t.length > most ? t.slice(0, most - 1).trim() + "…" : t; } });
    }

    function option(el, spec) {
        var css = getComputedStyle(el);
        var v = function (n, f) { return css.getPropertyValue(n).trim() || f; };
        var fg = v("--fg", "#111"), fg2 = v("--fg2", "#555"), fg3 = v("--fg3", "#777"), line = v("--line", "#ddd"), tile = v("--tile", "#fff");
        var font = v("--font", "Segoe UI, sans-serif");
        var multiDay = false;
        if (spec.times) {
            var lo = Infinity, hi = -Infinity;
            spec.series.forEach(function (s) { s.data.forEach(function (d) { lo = Math.min(lo, d[0]); hi = Math.max(hi, d[0]); }); });
            multiDay = hi - lo > 36 * 3600e3;
        }
        var yAxes = [{
            type: "value", min: spec.min, max: spec.max, interval: spec.interval,
            axisLine: { show: false }, axisTick: { show: false },
            splitLine: { lineStyle: { color: line, type: [3, 4] } },
            axisLabel: {
                color: fg3, fontWeight: 600, fontSize: 12,
                formatter: function (x) { var i = Math.round((x - spec.min) / spec.interval); return spec.ticks[i] != null ? spec.ticks[i] : ""; }
            }
        }];
        // The room there is: the names under the axis and the values are laid
        // out for the real width of the chart, on a phone as on a wide screen.
        var w = el.clientWidth || 600, h = el.clientHeight || 220;
        var n = Math.max(1, spec.cats ? spec.cats.length : 1);
        var tickW = spec.ticks.reduce(function (m, t) { return Math.max(m, t.length); }, 1) * 6.8 + 14;
        var refs = spec.series.filter(function (s) { return s.kind === "ref"; });
        // The name of a target at the end of its line, in a margin of its own;
        // on a narrow chart, over the line.
        var roomy = w >= 460;
        var right = refs.length && roomy ? Math.min(130, refs.reduce(function (m, s) { return Math.max(m, s.name.length); }, 0) * 6.4 + 16) : 14;
        var slot = Math.max(1, w - tickW - right - 8) / n;
        var plotH = Math.max(60, h - 70);
        var groups = {}, bars = 0;
        spec.series.forEach(function (s) { if (s.kind === "bar") { var k = s.stack || "#" + s.name; if (!groups[k]) { groups[k] = 1; bars++; } } });
        // Piled-up values are written inside the bars: room for « 1 027,6 t ».
        var piled = spec.series.some(function (s) { return s.kind === "bar" && s.stack && !aloneInPile(spec, s); });
        var barMax = spec.big ? 70 : piled ? 64 : 42;
        var barW = Math.min(barMax, slot * 0.8 / Math.max(1, bars));
        var places = Object.keys(groups);
        // Middle of a bar, in pixels from the axis.
        function centre(s, i) { return slot * (i + .5) + (places.indexOf(s.stack || "#" + s.name) - (bars - 1) / 2) * barW * 1.12; }
        // Values over bars without the unit the axis already says: « 636 »
        // beside « 1 000 kg », half as wide, so more of them fit.
        var unit = spec.ticks.length && spec.ticks.every(function (t) { return /\skg$/.test(t); }) ? /\skg$/ : null;
        function said(f) { return unit && f != null ? String(f).replace(unit, "") : f; }
        var curves = spec.series.filter(function (s) { return s.kind !== "bar" && s.kind !== "ref" && s.own == null; }).length;
        var series = spec.series.map(function (s) {
            var c = color(el, s.color), yi = 0;
            if (s.own != null) { yAxes.push({ type: "value", min: 0, max: s.own, show: false }); yi = yAxes.length - 1; }
            var data = s.data.map(function (d) {
                var item = { value: spec.times ? [d[0], d[1]] : d[1], f: d[2] };
                if (d[3]) item.label = { show: false };
                return item;
            });
            // Curves close together: the last value, the highest and the
            // lowest say enough; the others are in the tooltip.
            if (spec.labels && s.own == null && s.kind !== "bar" && s.kind !== "ref" && curves + bars > 1 && s.data.length > 6) {
                var last = -1, max = -1, min = -1;
                s.data.forEach(function (d, i) {
                    if (typeof d[1] !== "number") return;
                    last = i;
                    if (max < 0 || d[1] > s.data[max][1]) max = i;
                    if (min < 0 || d[1] < s.data[min][1]) min = i;
                });
                data.forEach(function (item, i) { if (i !== last && i !== max && i !== min) item.label = { show: false }; });
            }
            // Inside a piled-up bar: only where the value fits, in width too. A
            // pile of one value (each line in its colour) has it above.
            var alone = aloneInPile(spec, s);
            if (s.stack && s.kind === "bar") data.forEach(function (item, i) {
                var d = s.data[i];
                if (typeof d[1] !== "number" || d[2] == null) return;
                if (alone) { if (!d[1]) item.label = { show: false }; return; }
                var tall = Math.abs(d[1]) / Math.max(1e-9, spec.max - spec.min) * plotH;
                if (tall < 15 || textWidth(said(d[2]), 11) + 2 > barW) item.label = { show: false };
            });
            // Above a bar: not over a taller bar beside it (the value is then in
            // the tooltip), nor over the axis.
            var shift = [];
            if (s.kind === "bar" && !s.stack && s.own == null && spec.labels && spec.cats) data.forEach(function (item, i) {
                var d = s.data[i];
                if (typeof d[1] !== "number" || d[2] == null || item.label) return;
                var half = textWidth(said(d[2]), 12) / 2 + 1, x = Math.max(centre(s, i), half + 2), step = 5 / plotH * (spec.max - spec.min);
                var hidden = spec.series.some(function (t) {
                    return t.kind === "bar" && t.own == null && [i - 1, i, i + 1].some(function (j) {
                        var e = t.data[j];
                        return e && (t !== s || j !== i) && typeof e[1] === "number" && e[1] > d[1] + step && Math.abs(centre(t, j) - x) < half + barW / 2;
                    });
                });
                if (hidden) item.label = { show: false };
                else shift[i] = x - centre(s, i);
            });
            var o = {
                name: s.name, data: data, yAxisIndex: yi, itemStyle: { color: c }, emphasis: { focus: "series" },
                animationDuration: 700, animationDelay: function (i) { return Math.min(i, 40) * 20; }
            };
            var label = { show: !!spec.labels && s.own == null, color: fg2, fontWeight: 700, fontSize: 12, minMargin: 6, formatter: function (p) { return s.kind === "bar" ? said(p.data.f) : p.data.f; } };
            // Never one value over another; the first one beside the axis, not over it.
            o.labelLayout = shift.some(function (x) { return x > 0; })
                ? function (p) { return { hideOverlap: true, dx: shift[p.dataIndex] || 0 }; } : { hideOverlap: true };
            if (s.kind === "ref") {
                // In front of the bars, in a shade that reads on the card.
                var tone = ink(c, tile, 3);
                o.type = "line"; o.symbol = "none"; o.silent = true; o.z = 6;
                o.lineStyle = { color: tone, width: 2.5, type: [7, 5] };
                o.tooltip = { show: false };
                var held = s.data.filter(function (d) { return typeof d[1] === "number"; });
                var name = {
                    show: true, formatter: s.name, color: ink(c, tile, 4.5), fontWeight: 700, fontSize: 11,
                    backgroundColor: fade(tile, .85), padding: [1, 3], borderRadius: 3
                };
                if (held.length && held.every(function (d) { return d[1] === held[0][1]; })) {
                    // The same target all along: across the whole chart, also over a single day.
                    o.lineStyle.opacity = 0;
                    o.markLine = {
                        silent: true, symbol: "none", animation: false, z: 6,
                        lineStyle: { color: tone, width: 2.5, type: [7, 5] },
                        label: Object.assign({ position: roomy ? "end" : "insideEndTop", distance: roomy ? 4 : 2, width: roomy ? right - 10 : undefined, overflow: roomy ? "break" : "none" }, name),
                        data: [{ yAxis: held[0][1] }]
                    };
                } else o.endLabel = name;
            } else if (s.kind === "bar") {
                o.type = "bar"; o.barMaxWidth = barMax; o.barGap = "12%";
                if (s.stack) {
                    o.stack = s.stack;
                    if (alone) label.position = "top";
                    else { label.position = "inside"; label.color = onColor(c); label.fontSize = 11; }
                }
                else { label.position = "top"; o.itemStyle.borderRadius = [5, 5, 0, 0]; }
                o.label = label;
            } else {
                o.type = s.kind === "points" ? "scatter" : "line";
                o.symbolSize = s.kind === "points" ? 11 : 7;
                if (o.type === "line") {
                    o.showSymbol = s.data.length <= 60;
                    o.lineStyle = { width: 3, color: c };
                    if (s.step) o.step = "end"; else o.smooth = 0.3;
                    o.symbol = "circle";
                    o.emphasis = { focus: "series", scale: 1.6 };
                    // Area: fading from the line to the axis.
                    if (s.kind === "area") o.areaStyle = { color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [{ offset: 0, color: fade(c, .38) }, { offset: 1, color: fade(c, 0) }]) };
                }
                label.position = "top"; o.label = label;
            }
            return o;
        });
        // Bars crossed by a curve: their values are drawn over the curve, not
        // under it (ECharts draws a label with its own series only). Nothing
        // else is seen of this copy, and the tooltip skips it (no f).
        if (spec.labels && bars === 1 && !onTv(el, spec) && spec.series.some(function (s) { return s.kind === "line" || s.kind === "area"; }))
            series.slice().forEach(function (o, i) {
                if (o.type !== "bar" || o.stack) return;
                series.push({
                    name: o.name, type: "scatter", yAxisIndex: o.yAxisIndex, silent: true, z: 7, symbolSize: 2, itemStyle: { color: "transparent" },
                    animationDuration: 700, labelLayout: o.labelLayout, blur: { label: { opacity: 1 } },
                    label: Object.assign({}, o.label, { textBorderColor: tile, textBorderWidth: 3, formatter: function (p) { return said(spec.series[i].data[p.dataIndex][2]); } }),
                    data: o.data.map(function (item) { return { value: item.value, label: item.label }; })
                });
                o.label = { show: false };
            });
        var x = spec.times
            ? {
                type: "time", axisLine: { lineStyle: { color: line } }, axisTick: { show: false }, splitLine: { show: false },
                axisLabel: { color: fg3, fontWeight: 600, fontSize: 12, hideOverlap: true, formatter: function (ms) { return timeText(ms, multiDay); } }
            }
            : {
                type: "category", data: spec.cats, axisLine: { lineStyle: { color: line } }, axisTick: { show: false },
                axisLabel: axisNames(spec.cats || [], slot, fg3, el.clientHeight || 230)
            };
        // The first slanted names start left of the axis: room for them.
        var lean = 0;
        if (x.axisLabel.rotate)
            spec.cats.slice(0, 8).forEach(function (t, i) { lean = Math.max(lean, Math.min(x.axisLabel.most, t.length) * 5.9 + 8 - slot * (i + .5) - tickW); });
        var byItem = spec.times && spec.series.some(function (s) { return s.kind === "points"; });
        var zoomable = !!spec.times || (spec.cats && spec.cats.length > 12);
        return {
            animation: true,
            useUTC: true, // the times are the plant's wall-clock times, sent as UTC
            textStyle: { fontFamily: font },
            grid: { left: 8 + lean, right: right, top: 26, bottom: spec.big ? 44 : zoomable ? 30 : 6, containLabel: true },
            legend: { show: false },
            tooltip: {
                trigger: byItem ? "item" : "axis", confine: true,
                backgroundColor: tile, borderColor: line, textStyle: { color: fg, fontSize: 13 },
                axisPointer: { type: spec.times ? "line" : "shadow", shadowStyle: { color: "rgba(127,127,127,.08)" } },
                formatter: function (ps) {
                    ps = Array.isArray(ps) ? ps : [ps];
                    if (!ps.length) return "";
                    var head = spec.times ? timeText(ps[0].value[0], multiDay) : ps[0].name;
                    return "<b>" + esc(head) + "</b>" + ps.filter(function (p) { return p.data && p.data.f != null; }).map(function (p) {
                        return "<br/>" + p.marker + esc(p.seriesName) + " : <b>" + esc(p.data.f) + "</b>";
                    }).join("");
                }
            },
            // Zoom: a slider under every chart that has more to show than its
            // width holds (and in the enlarged view); in a page the wheel
            // zooms with Ctrl only, so it still scrolls the page.
            dataZoom: spec.big || zoomable
                ? [{ type: "inside", filterMode: "none", zoomOnMouseWheel: spec.big ? true : "ctrl", moveOnMouseWheel: false },
                   { type: "slider", height: spec.big ? 20 : 14, bottom: spec.big ? 8 : 4, filterMode: "none", borderColor: line, textStyle: { color: fg3 },
                     showDetail: !!spec.big, brushSelect: false,
                     fillerColor: "rgba(127,127,127,.15)", handleSize: "110%",
                     dataBackground: { lineStyle: { color: fg3, opacity: .5 }, areaStyle: { color: line } },
                     labelFormatter: spec.times ? function (ms) { return timeText(ms, multiDay); } : undefined }]
                : [],
            xAxis: x, yAxis: yAxes, series: series
        };
    }

    // ---------- Écran TV (.tv-fit): the same chart, readable from 6 to 8 m ----------
    function onTv(el, spec) { return !spec.big && spec.kind !== "heat" && !!el.closest(".tv-fit"); }

    function rgb(c) {
        var m = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})/i.exec(c);
        if (m) return [parseInt(m[1], 16), parseInt(m[2], 16), parseInt(m[3], 16)];
        m = /rgba?\(([^,]+),([^,]+),([^,)]+)/.exec(c);
        return m ? [+m[1], +m[2], +m[3]] : [80, 80, 80];
    }
    function lum(c) {
        var v = c.map(function (x) { x /= 255; return x <= 0.03928 ? x / 12.92 : Math.pow((x + 0.055) / 1.055, 2.4); });
        return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2];
    }
    function light(c) { return "rgb(" + rgb(c).map(function (x) { return Math.round(x + (255 - x) * 0.22); }).join(",") + ")"; }
    // Text over a bar of this colour.
    function onColor(c) { return contrast(rgb(c), [255, 255, 255]) >= 4 ? "#fff" : "#0B1220"; }
    // A series whose bars have nothing else piled on them.
    // Width of a value as it is drawn (the bold of the labels), in pixels.
    var ruler = null;
    function textWidth(text, size) {
        ruler = ruler || document.createElement("canvas").getContext("2d");
        ruler.font = "700 " + size + "px " + (getComputedStyle(document.body).fontFamily || "sans-serif");
        return ruler.measureText(String(text)).width;
    }
    function aloneInPile(spec, s) {
        return !!s.stack && s.data.every(function (d, k) {
            return !d[1] || spec.series.every(function (t) { return t === s || t.kind === "ref" || t.stack !== s.stack || !t.data[k] || !t.data[k][1]; });
        });
    }
    function contrast(a, b) { var x = lum(a), y = lum(b); return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05); }
    // The series' colour, moved away from the card's until it reads on it.
    function ink(c, ground, least) {
        var v = rgb(c), g = rgb(ground), to = lum(g) > 0.4 ? 0 : 255;
        for (var i = 0; i < 20 && contrast(v, g) < (least || 6); i++) v = v.map(function (x) { return Math.round(x + (to - x) * 0.12); });
        return "rgb(" + v.join(",") + ")";
    }

    // One or two days on a curve is a lone dot: wide bars with their value
    // until there are three (the user's own choice of kind stays).
    function tvSpec(spec) {
        if (!spec.auto || spec.times || !spec.cats || spec.cats.length > 2 || spec.min > 0) return spec;
        var copy = Object.assign({}, spec);
        copy.series = spec.series.map(function (s) {
            return s.own == null && (s.kind === "line" || s.kind === "area") && !s.step ? Object.assign({}, s, { kind: "bar" }) : s;
        });
        return copy;
    }

    // "Cible 65 %" on two lines, its value taken from the line when its name has none.
    function refText(s, value) {
        var m = /^(\D+?)\s+(\d.*)$/.exec(s.name);
        return m ? m[1] + "\n" + m[2] : value == null ? s.name : s.name + "\n" + value;
    }

    // The values of curves (and of bars too close together), one by one: the
    // last of each series first, then its highest and lowest, then the
    // others; above its point, under it or a little further, wherever it
    // touches no other; else left out (never one over another).
    function place(list, opt, spec, g) {
        var taken = [], todo = [], pw = g.w - g.left - g.right, ph = g.h - g.head - g.foot;
        var t0 = Infinity, t1 = -Infinity;
        if (spec.times) spec.series.forEach(function (s) { s.data.forEach(function (d) { t0 = Math.min(t0, d[0]); t1 = Math.max(t1, d[0]); }); });
        // Not over the name of a target, nor (if it can be helped) over a curve.
        var curves = [];
        function yOf(v) { return g.head + (g.hi - v) / Math.max(1e-9, g.hi - g.lo) * ph; }
        spec.series.forEach(function (s) {
            var vals = s.data.filter(function (d) { return typeof d[1] === "number"; });
            if (s.kind === "ref" && g.right > 24 && vals.length) {
                var ty = yOf(vals[0][1]);
                taken.push({ l: g.w - g.right + 2, r: g.w, t: ty - 34, b: ty + 34 });
            }
        });
        function onCurve(r) { return curves.some(function (c) { return c[0] > r.l + 4 && c[0] < r.r - 4 && c[1] > r.t + 5 && c[1] < r.b - 5; }); }
        var bar = 0;
        list.forEach(function (e) {
            var g0 = e.o.type === "bar" ? bar++ : -1;
            e.s.data.forEach(function (d, k) {
                if (typeof d[1] !== "number" || d[3] || d[2] == null || d[2] === "") return;
                var rank = k === e.last ? 0 : k === e.max ? 1 : k === e.min ? 2 : 3;
                var slot = pw / g.n;
                var x = spec.times ? g.left + (t1 > t0 ? (d[0] - t0) / (t1 - t0) : 0.5) * pw
                    : g0 >= 0 ? g.left + slot * (k + 0.09 + (g0 + 0.5) * 0.82 / g.groups) : g.left + slot * (k + 0.5);
                var py = g.head + (g.hi - d[1]) / Math.max(1e-9, g.hi - g.lo) * ph;
                todo.push({ e: e, k: k, rank: rank, x: x, y: py, text: d[2], neg: g0 >= 0 && d[1] < 0, bar: g0 >= 0 });
            });
        });
        list.forEach(function (e) {
            if (e.o.type === "bar") return;
            var pts = todo.filter(function (t) { return t.e === e; });
            pts.forEach(function (a, q) {
                var b = pts[q + 1];
                if (!b) { curves.push([a.x, a.y]); return; }
                for (var f = 0; f < 1; f += 0.1) curves.push([a.x + (b.x - a.x) * f, a.y + (b.y - a.y) * f]);
            });
        });
        // Evenly spread among the others: every 8th, every 4th, every 2nd.
        function turn(k) { return k % 8 === 0 ? 0 : k % 4 === 0 ? 1 : k % 2 === 0 ? 2 : 3; }
        todo.sort(function (a, b) { return a.rank - b.rank || turn(a.k) - turn(b.k) || a.k - b.k; });
        todo.forEach(function (t) {
            var item = t.e.o.data[t.k], fs = g.all ? g.fs : t.rank === 0 ? 36 : t.rank < 3 ? 32 : 28;
            var tw = t.text.length * fs * 0.6 + 6, th = fs * 1.06, gap = 14;
            var xs = [0];
            if (t.x - tw / 2 < g.left + 2) xs = [g.left + 2 - (t.x - tw / 2)];
            else if (t.x + tw / 2 > g.w - 4) xs = [g.w - 4 - (t.x + tw / 2)];
            var up = -gap - th / 2, down = gap + th / 2;
            var ys = t.neg ? [down] : t.bar ? [up] : [up, down, up - th * 0.7, down + th * 0.7, up - th * 1.4, down + th * 1.4];
            // Free of any curve first; a key value may lie on one (it has its own ground).
            var tries = t.bar ? ys.length : t.rank < 3 ? ys.length * 2 : ys.length;
            for (var m = 0; m < tries; m++) {
                var j = m % ys.length;
                var cx = t.x + xs[0], cy = t.y + ys[j];
                var r = { l: cx - tw / 2, r: cx + tw / 2, t: cy - th / 2, b: cy + th / 2 };
                if (r.t < 0 || r.b > g.h - g.foot + (t.neg ? 12 : 4)) continue;
                if (taken.some(function (q) { return r.l < q.r && r.r > q.l && r.t < q.b && r.b > q.t; })) continue;
                if (!t.bar && m < ys.length && onCurve(r)) continue;
                taken.push(r);
                item.label = Object.assign(item.label || {}, { show: true, fontSize: fs, position: "inside", align: "center", verticalAlign: "middle", offset: [xs[0], ys[j]], backgroundColor: g.ground, borderRadius: 8, padding: [1, 4] });
                if (t.bar) item.label = Object.assign(item.label, { position: t.neg ? "bottom" : "top", offset: [0, 0], backgroundColor: "transparent" });
                return;
            }
            item.label = Object.assign(item.label || {}, { show: false });
        });
    }

    function tvOption(el, spec, opt) {
        var css = getComputedStyle(el);
        var v = function (n, f) { return css.getPropertyValue(n).trim() || f; };
        var fg = v("--fg", "#111"), fg2 = v("--fg2", "#444"), tile = v("--tile", "#fff");
        var w = el.clientWidth || 600, h = el.clientHeight || 220, AXIS = 26;
        var n = spec.times ? spec.series.reduce(function (m, s) { return Math.max(m, s.data.length); }, 1) : Math.max(1, spec.cats.length);
        var measured = spec.series.filter(function (s) { return s.kind !== "ref" && s.own == null; });
        var longest = 1;
        measured.forEach(function (s) { s.data.forEach(function (d) { if (d[2] != null && d[2] !== "") longest = Math.max(longest, d[2].length); }); });
        var right = 24;
        spec.series.forEach(function (s) {
            var vals = s.data.filter(function (d) { return typeof d[1] === "number"; });
            if (s.kind !== "ref" || !vals.length || !vals.every(function (d) { return d[1] === vals[0][1]; })) return;
            refText(s, vals[0][2]).split("\n").forEach(function (t) { right = Math.max(right, t.length * 16.5 + 22); });
        });
        var tickW = spec.ticks.reduce(function (m, t) { return Math.max(m, t.length); }, 1) * AXIS * 0.56 + 14;
        var plot = Math.max(100, w - right - tickW), slot = plot / n;
        var stacks = {}, groups = 0, stacked = false;
        measured.forEach(function (s) {
            if (s.kind !== "bar") return;
            if (!s.stack) groups++;
            else { stacked = true; if (!stacks[s.stack]) { stacks[s.stack] = 1; groups++; } }
        });
        var lines = measured.filter(function (s) { return s.kind !== "bar"; }).length, mixed = lines > 0 && groups > 0 && !stacked;
        // The largest size at which every value has its place, else the key
        // values only (last, highest, lowest) and the others that fit.
        var width = function (fs) { return longest * fs * 0.56 + 8; };
        var top = Math.max(28, Math.min(46, h / 6)), fs = 28, all = false;
        for (var f = Math.floor(top); f >= 28; f -= 2)
            if (width(f) * Math.max(1, groups) <= slot) { fs = f; all = true; break; }
        if (lines > 1 && all) fs = Math.min(fs, Math.max(28, h / (lines * 3.2)));
        var head = Math.round(fs + 16);

        var y = opt.yAxis[0], ticks = spec.ticks.length;
        var inner = Math.max(60, h - head - 50);
        var every = Math.max(1, Math.ceil(ticks * (AXIS + 10) / inner));
        y.axisLabel = Object.assign({}, y.axisLabel, {
            color: fg2, fontSize: AXIS,
            formatter: function (x) { var i = Math.round((x - spec.min) / spec.interval); return i % every === 0 && spec.ticks[i] != null ? spec.ticks[i] : ""; }
        });
        y.splitLine = { lineStyle: Object.assign({}, y.splitLine.lineStyle, { width: 1.5 }) };
        var x = opt.xAxis;
        x.axisLabel = Object.assign({}, x.axisLabel, { color: fg, fontSize: AXIS, rotate: 0, width: undefined, overflow: undefined, lineHeight: undefined });
        if (!spec.times) {
            var names = spec.cats.reduce(function (m, c) { return Math.max(m, c.length); }, 0);
            if (n <= 8 && names * AXIS * 0.55 > slot)
                x.axisLabel = Object.assign(x.axisLabel, { interval: 0, hideOverlap: false, width: slot - 10, overflow: "break", lineHeight: AXIS + 2, formatter: undefined });
            else
                x.axisLabel = Object.assign(x.axisLabel, n <= 8 ? { interval: 0, hideOverlap: false } : { interval: "auto", hideOverlap: true });
        }
        opt.grid = Object.assign({}, opt.grid, { top: head, right: right, left: 14 });
        // Room under the bars below zero for their value.
        var low = 0;
        measured.forEach(function (s) { if (s.kind === "bar" && !s.stack) s.data.forEach(function (d) { if (typeof d[1] === "number") low = Math.min(low, d[1]); }); });
        if (low < 0) {
            var range = spec.max - spec.min, need = (fs + 14) / inner * range;
            if (low - spec.min < need) y.min = spec.min - spec.interval * Math.ceil((need - (low - spec.min)) / spec.interval);
        }

        var free = [];
        opt.series.forEach(function (o, i) {
            // The TV places its own values (place()).
            delete o.labelLayout;
            if (o.type !== "line" || spec.series[i].kind !== "ref") o.data.forEach(function (item) { if (item && item.label) delete item.label; });
            var s = spec.series[i], c = color(el, s.color);
            if (s.kind === "ref") {
                o.lineStyle = Object.assign({}, o.lineStyle, { width: 4, type: [14, 10], opacity: 1 });
                o.endLabel = { show: false };
                var vals = s.data.filter(function (d) { return typeof d[1] === "number"; });
                if (vals.length && vals.every(function (d) { return d[1] === vals[0][1]; })) {
                    // A line across the whole chart, also over a single day.
                    o.lineStyle.opacity = 0;
                    o.markLine = {
                        silent: true, symbol: "none", animation: false,
                        lineStyle: { color: ink(c, tile), width: 4, type: [14, 10] },
                        // At the end of the line, in a margin of its own: over no value.
                        label: { show: true, position: "end", distance: 8, fontSize: 28, lineHeight: 30, fontWeight: 800, color: ink(c, tile), formatter: refText(s, vals[0][2]) },
                        data: [{ yAxis: vals[0][1] }]
                    };
                }
                return;
            }
            if (o.type === "line") {
                o.lineStyle = Object.assign({}, o.lineStyle, { width: 7, shadowColor: fade(c, 0.45), shadowBlur: 12, shadowOffsetY: 6 });
                o.symbolSize = n > 20 ? 12 : 18;
                o.itemStyle = Object.assign({}, o.itemStyle, { borderColor: tile, borderWidth: 3 });
            }
            if (o.type === "scatter") o.symbolSize = 18;
            if (o.type === "bar") { 
                o.itemStyle = Object.assign({}, o.itemStyle, { color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [{ offset: 0, color: light(c) }, { offset: 1, color: c }]) });
                if (!s.stack) o.itemStyle.borderRadius = [12, 12, 0, 0];
                o.barMaxWidth = 320; o.barCategoryGap = n > 8 ? "18%" : "14%"; o.barGap = "6%"; }
            if (s.own != null) return;
            var last = -1, max = -1, min = -1;
            s.data.forEach(function (d, k) {
                if (typeof d[1] !== "number") return;
                last = k;
                if (max < 0 || d[1] > s.data[max][1]) max = k;
                if (min < 0 || d[1] < s.data[min][1]) min = k;
            });
            var tone = ink(c, tile);
            o.label = Object.assign({}, o.label, { show: true, color: tone, fontSize: fs, fontWeight: 800 });
            // A "stack" of one value per bar (each line in its colour): its value above it.
            var alone = aloneInPile(spec, s);
            if (alone) o.label.position = "top";
            else if (s.stack) o.label.fontSize = Math.max(28, Math.min(fs, 40));
            var mix = s.stack && !alone ? onColor(c) : null;
            if (mix) o.label.color = mix;
            o.data.forEach(function (item, k) {
                var d = s.data[k];
                if (!item || typeof d[1] !== "number") return;
                if (d[3] || (alone && !d[1])) { item.label = { show: false }; return; } // a 0: nothing to say
                var lab = {};
                if (s.stack && !alone) {
                    var px = Math.abs(d[1]) / Math.max(1e-9, spec.max - spec.min) * inner;
                    if (px < o.label.fontSize + 2) lab.show = false;
                } else if (o.type === "bar") {
                    if (d[1] < 0) lab.position = "bottom";
                    else if (mixed) {
                        // Bars under a line: their value inside, the line's above it.
                        if (d[1] / Math.max(1e-9, spec.max - spec.min) * inner < fs + 24) lab.show = false;
                        lab.position = "insideBottom"; lab.distance = 12;
                        lab.color = onColor(c);
                    }
                }
                if (!all && (!s.stack || alone)) {
                    var key = k === last || k === max || k === min;
                    lab.fontSize = k === last ? 36 : key ? 32 : 28;
                    // At the ends, inwards: not over the axis nor the target's name.
                    if (o.type !== "bar" && k === 0) lab.align = "left";
                    else if (o.type !== "bar" && k === s.data.length - 1) lab.align = "right";
                }
                if (Object.keys(lab).length) item.label = Object.assign(item.label || {}, lab);
            });
            if (s.stack && !alone) o.labelLayout = { hideOverlap: true };
            else if (o.type !== "bar" || !all) free.push({ s: s, o: o, i: i, last: last, max: max, min: min });
        });
        if (free.length) place(free, opt, spec, { w: w, h: h, n: n, left: 14 + tickW, right: right, head: head, foot: 46 + (opt.dataZoom && opt.dataZoom.length ? 30 : 0), lo: y.min != null ? y.min : spec.min, hi: spec.max, fs: fs, all: all, groups: groups, ground: fade(tile, 0.86) });
        return opt;
    }

    // A grid of counts (SpigaHeatmap: stops per weekday and hour): the cells
    // in the blues of the theme, a scale that filters them (drag its ends),
    // the shifts named under the hours.
    function heatOption(el, spec) {
        var css = getComputedStyle(el);
        var v = function (n, f) { return css.getPropertyValue(n).trim() || f; };
        var fg = v("--fg", "#111"), fg3 = v("--fg3", "#777"), line = v("--line", "#ddd"), tile = v("--tile", "#fff");
        var dark = !!el.closest("[data-theme='dark']");
        var blues = dark ? ["#104281", "#1C5CAB", "#2A78D6", "#5598E7", "#9EC5F4"] : ["#CDE2FB", "#9EC5F4", "#5598E7", "#2A78D6", "#1C5CAB"];
        return {
            animation: true,
            textStyle: { fontFamily: v("--font", "Segoe UI, sans-serif") },
            grid: { left: 8, right: 8, top: 34, bottom: spec.bands && spec.bands.length ? 30 : 6, containLabel: true },
            tooltip: {
                confine: true, backgroundColor: tile, borderColor: line, textStyle: { color: fg, fontSize: 13 },
                formatter: function (p) { return esc(p.data[3]); }
            },
            visualMap: {
                // min 1: a cell without stops is out of the scale, in grey.
                min: 1, max: Math.max(1, spec.max), calculable: true, dimension: 2, orient: "horizontal", right: 0, top: 0, itemHeight: 120, itemWidth: 10,
                text: ["plus", "moins"], textStyle: { color: fg3 }, inRange: { color: blues }, outOfRange: { color: [dark ? "#22272F" : "#EEF1F5"] }
            },
            xAxis: { type: "category", data: spec.xs, splitArea: { show: false }, axisLine: { lineStyle: { color: line } }, axisTick: { show: false },
                axisLabel: { color: fg3, fontSize: 11 } },
            yAxis: { type: "category", data: spec.ys, inverse: true, axisLine: { show: false }, axisTick: { show: false },
                axisLabel: { color: fg3, fontWeight: 600, fontSize: 12 } },
            series: [{
                type: "heatmap", data: spec.data,
                itemStyle: { borderColor: tile, borderWidth: 3, borderRadius: 5 },
                label: { show: true, fontSize: 11, fontWeight: 700, color: dark ? "#fff" : "#0B1220", formatter: function (p) { return p.data[2] > 0 ? p.data[2] : ""; } },
                emphasis: { itemStyle: { shadowBlur: 12, shadowColor: "rgba(0,0,0,.35)" } },
                markArea: spec.bands && spec.bands.length ? {
                    silent: true, itemStyle: { color: "transparent", borderColor: line, borderWidth: 0 },
                    label: { position: "bottom", distance: 26, color: fg3, fontSize: 11, fontWeight: 600 },
                    data: spec.bands.map(function (b) { return [{ name: b.label, xAxis: b.from }, { xAxis: b.to }]; })
                } : undefined
            }]
        };
    }

    // A new chart grows from its baseline; the same chart with new values
    // (data refresh, same series) moves its bars and points to them.
    function draw(el) {
        var existing = echarts.getInstanceByDom(el);
        var chart = existing || echarts.init(el, null, { renderer: "svg" });
        if (el.__spSpec.kind === "heat") {
            chart.setOption(heatOption(el, el.__spSpec), true);
            return;
        }
        el.__spWidth = el.clientWidth;
        var tv = onTv(el, el.__spSpec), spec = tv ? tvSpec(el.__spSpec) : el.__spSpec;
        var opt = option(el, spec);
        if (tv) opt = tvOption(el, spec, opt);
        var names = spec.series.map(function (s) { return s.name + "|" + s.kind; }).join(";");
        opt.series.forEach(function (s, i) { s.id = s.name + "#" + i; });
        if (existing && el.__spNames === names)
            chart.setOption(opt, { replaceMerge: ["series", "xAxis", "yAxis", "dataZoom"] });
        else
            chart.setOption(opt, true);
        el.__spNames = names;
    }

    // The theme is a data-theme attribute on .spiga-root.
    new MutationObserver(function () {
        live.forEach(function (el) { if (el.isConnected) draw(el); else live.delete(el); });
    }).observe(document.documentElement, { attributes: true, subtree: true, attributeFilter: ["data-theme"] });

    return {
        set: function (el, json) {
            if (!el || !window.echarts) return;
            el.__spSpec = JSON.parse(json);
            draw(el);
            if (!el.__spResize) {
                el.__spResize = new ResizeObserver(function () { var c = echarts.getInstanceByDom(el); if (!c || !el.clientWidth) return; c.resize(); if (el.__spSpec && el.__spSpec.kind !== "heat" && (onTv(el, el.__spSpec) || Math.abs(el.clientWidth - (el.__spWidth || 0)) > 24)) draw(el); });
                el.__spResize.observe(el);
            }
            live.add(el);
            if (window.spigaTvFit && onTv(el, el.__spSpec)) window.spigaTvFit.refit();
        },
        // SpigaChart.OnPick: a click anywhere in the column of a label, so that
        // a very short bar can be chosen too. A double click enlarges instead.
        pick: function (el, ref) {
            if (!el || el.__spPick) return;
            el.__spPick = true;
            el.style.cursor = "pointer";
            var timer = null;
            el.addEventListener("dblclick", function () { clearTimeout(timer); timer = null; });
            el.addEventListener("click", function (e) {
                clearTimeout(timer);
                timer = null;
                var c = window.echarts && echarts.getInstanceByDom(el);
                if (!c || e.detail > 1) return;
                var box = el.getBoundingClientRect(), at = [e.clientX - box.left, e.clientY - box.top];
                if (!c.containPixel("grid", at)) return;
                var index = c.convertFromPixel({ xAxisIndex: 0, yAxisIndex: 0 }, at)[0];
                timer = setTimeout(function () { ref.invokeMethodAsync("Picked", Math.round(index)).catch(function () { }); }, 280);
            });
        },
        resetZoom: function (el) {
            var c = el && window.echarts && echarts.getInstanceByDom(el);
            if (c) c.dispatchAction({ type: "dataZoom", start: 0, end: 100 });
        },
        dispose: function (el) {
            if (!el) return;
            live.delete(el);
            if (el.__spResize) { el.__spResize.disconnect(); el.__spResize = null; }
            var c = window.echarts && echarts.getInstanceByDom(el);
            if (c) c.dispose();
        }
    };
})();
