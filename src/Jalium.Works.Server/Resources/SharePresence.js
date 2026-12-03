"use strict";

function createSharedPresence(byId, request, position, previewRevision, showPdfPage) {
    const panel = byId("presence-panel");
    const toggle = byId("presence-toggle");
    const mode = byId("presence-mode");
    const status = byId("presence-status");
    const entries = byId("presence-people");
    let current;
    let displayed = "";

    function setVisible(visible) {
        panel.hidden = !visible;
        toggle.setAttribute("aria-expanded", String(visible));
    }

    function controls(state, count) {
        toggle.textContent = count ? "协作者 · " + count : "协作者";
        mode.hidden = !(state?.session.document.access > 0);
        mode.textContent = state?.sharing ? "切换到观看" : "共享审阅位置";
    }

    function send(state, suffix, options) {
        return request(state.session, "/presence" + suffix, options);
    }

    function setDocument(session) {
        suspend();
        if (!session) return;
        const state = { session, connection: crypto.randomUUID(), sequence: 0, sharing: false };
        current = state;
        toggle.hidden = false;
        status.textContent = "正在连接…";
        controls(state);
        void pulse(state);
    }

    function suspend() {
        const old = current;
        current = undefined;
        if (old) {
            clearTimeout(old.timer);
            old.request?.abort();
            void send(old, "/" + old.connection, { method: "DELETE", keepalive: true }).catch(() => {});
        }
        toggle.hidden = true;
        setVisible(false);
        status.textContent = "";
        entries.replaceChildren();
        displayed = "";
    }

    async function pulse(state) {
        let delay = 1800;
        const request = new AbortController();
        state.request = request;
        const timeout = setTimeout(() => request.abort(), 5000);
        try {
            const selection = state.sharing ? position() : undefined;
            const snapshot = await (await send(state, "", {
                method: "POST",
                signal: request.signal,
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ connectionId: state.connection, sequence: state.sequence,
                    mode: state.sharing ? 1 : 0, ...selection })
            })).json();
            if (state !== current) return;
            state.sequence++;
            render(state, snapshot);
        } catch (error) {
            if (current !== state) return;
            if (error.code === "PRESENCE_EXPIRED") {
                state.connection = crypto.randomUUID();
                state.sequence = 0;
                render(state, null, "正在重新加入…");
                delay = 250;
            } else {
                render(state, null, error.code === "PRESENCE_FULL" ? "协作人数已达上限" : "协作连接暂不可用");
                delay = 3500;
            }
        } finally {
            clearTimeout(timeout);
            state.request = undefined;
            if (current === state) state.timer = setTimeout(() => pulse(state), delay);
        }
    }

    function letter(column) {
        let label = "";
        for (let i = column + 1; i > 0; i = Math.floor((i - 1) / 26))
            label = String.fromCharCode(65 + (i - 1) % 26) + label;
        return label;
    }

    function describe(spot) {
        if (!spot) return "";
        if (spot.kind === "page") return "第 " + spot.pageNumber + " 页";
        if (spot.kind === "cells") {
            const first = letter(spot.left) + (spot.top + 1);
            const last = letter(spot.right) + (spot.bottom + 1);
            return first === last ? first : first + ":" + last;
        }
        if (spot.kind === "text") {
            if (spot.startParagraph !== spot.endParagraph) return "跨段落选区";
            const length = spot.endOffset - spot.startOffset;
            return length ? "文字选区 · " + length + " 字符" : "文字光标 · 字符 " + (spot.caretOffset + 1);
        }
        if (spot.kind === "slide") return spot.objectIds.length ? "幻灯片 · " + spot.objectIds.length + " 个对象" : "幻灯片";
        return "";
    }

    function render(state, snapshot, message) {
        const peers = (snapshot?.participants ?? []).filter(peer => peer.id !== snapshot.selfId);
        controls(state, snapshot?.participants.length);
        status.textContent = message ?? (peers.length === 0 ? "暂无其他协作者" : state.sharing ? "共享审阅位置" : "观看模式");
        const currentPreview = snapshot?.revision === previewRevision();
        const rows = peers.map(peer => {
            const location = currentPreview ? peer.location : undefined;
            return { id: peer.id, label: peer.label, color: peer.color,
                activity: peer.mode === 0 ? "观看" : peer.access === 1 ? "审阅" : "编辑",
                location: describe(location), page: location?.pageNumber };
        });
        const digest = JSON.stringify(rows);
        if (digest === displayed) return;
        displayed = digest;
        const focusId = document.activeElement?.dataset.participant;
        entries.replaceChildren(...rows.map(row => {
            const item = document.createElement("li");
            const dot = document.createElement("span");
            dot.className = "presence-color presence-color-" + row.color;
            dot.setAttribute("aria-hidden", "true");
            const label = document.createElement("strong");
            label.textContent = row.label;
            const detail = document.createElement("small");
            detail.textContent = row.activity + (row.location ? " · " + row.location : "");
            item.append(dot, label, detail);
            if (row.page) {
                const jump = document.createElement("button");
                jump.type = "button";
                jump.textContent = "定位";
                jump.dataset.participant = row.id;
                jump.setAttribute("aria-label", "定位到" + row.label + "所在页");
                jump.addEventListener("click", () => showPdfPage(row.page));
                item.append(jump);
            }
            return item;
        }));
        if (focusId)
            Array.from(entries.querySelectorAll("button")).find(button => button.dataset.participant === focusId)?.focus();
    }

    toggle.addEventListener("click", () => setVisible(panel.hidden));
    mode.addEventListener("click", () => {
        const state = current;
        if (!state || state.session.document.access === 0) return;
        state.sharing = !state.sharing;
        mode.textContent = state.sharing ? "切换到观看" : "共享审阅位置";
        status.textContent = state.sharing ? "共享审阅位置" : "观看模式";
        if (!state.request) {
            clearTimeout(state.timer);
            void pulse(state);
        }
    });
    return { setDocument, suspend };
}
