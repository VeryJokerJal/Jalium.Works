"use strict";

function createSharedReview(byId, request, showPdfPage, refreshPreview) {
    const panel = byId("review-panel");
    const status = byId("review-status");
    const body = byId("review-body");
    const quote = byId("review-quote");
    const position = byId("review-position");
    const cell = byId("review-cell");
    const actions = ["prev", "next", "jump", "locate", "earlier", "later", "refresh", "post", "cancel"];
    const button = name => byId("review-" + name);
    let documentId, session, board, reply, pending, preview, busy = false;

    function setDocument(opened, revision) {
        const incomingId = opened?.document.documentId;
        if (!opened || documentId !== incomingId) {
            body.value = "";
            quote.value = "";
            pending = undefined;
        }
        documentId = incomingId;
        session = opened?.document.access > 0 ? opened : undefined;
        busy = false;
        preview = revision;
        board = undefined;
        reply = undefined;
        render();
        setVisible(false);
        button("toggle").hidden = !session;
    }

    function setVisible(visible) {
        panel.hidden = !visible;
        button("toggle").setAttribute("aria-expanded", String(visible));
        byId("reading").classList.toggle("has-review", visible);
    }

    function suspend(message) {
        session = undefined;
        busy = false;
        board = undefined;
        reply = undefined;
        render();
        status.textContent = message ?? "";
        if (!message) setVisible(false);
        button("toggle").hidden = true;
    }

    function presencePosition() {
        const target = board?.target;
        if (!session || panel.hidden || !target || board.revision !== preview) return undefined;
        let location;
        switch (session.document.kind) {
            case 0:
                location = { kind: "text", startParagraph: target.id, startOffset: 0, endParagraph: target.id,
                    endOffset: 0, caretParagraph: target.id, caretOffset: 0 };
                break;
            case 1: {
                const address = /^([A-Z]{1,3})(\d+)$/.exec(target.cell);
                if (!address) return undefined;
                let column = 0;
                for (const part of address[1]) column = column * 26 + part.charCodeAt(0) - 64;
                const row = Number(address[2]) - 1;
                column--;
                location = { kind: "cells", sheetId: target.id, top: row, bottom: row, left: column, right: column,
                    caretRow: row, caretColumn: column };
                break;
            }
            case 2:
                location = { kind: "slide", slideId: target.id, objectIds: [] };
                break;
            case 3:
                if (!target.pdfPageNumber) return undefined;
                location = { kind: "page", pageNumber: target.pdfPageNumber };
                break;
            default: return undefined;
        }
        return { revision: board.revision, location };
    }

    async function open() {
        if (!session) return;
        setVisible(true);
        if (!board) await run(() => load(1, null, 0));
    }

    async function load(target, address, offset) {
        const active = session;
        const path = new URLSearchParams({ position: String(target), offset: String(offset) });
        if (address) path.set("cell", address);
        const next = await (await request(active, "/review?" + path)).json();
        if (active !== session) return;
        if (board?.target?.id !== next.target?.id || board?.target?.cell !== next.target?.cell) reply = undefined;
        board = next;
        if (next.target?.pdfPageNumber) showPdfPage(next.target.pdfPageNumber);
        render();
    }

    function updatePreview(revision) {
        preview = revision;
        if (board) version();
    }

    function version() {
        byId("review-version").textContent = board ? board.revision === preview
            ? "修订 " + board.revision
            : "审阅修订 " + board.revision + " · 页面预览修订 " + preview : "";
    }

    function thread() {
        return reply ?? (board?.target?.cell ? board.messages[0]?.threadId : undefined);
    }

    function render() {
        version();
        const target = board?.target;
        const entries = byId("review-messages");
        byId("review-target").textContent = target?.label ?? "";
        byId("review-excerpt").textContent = target?.excerpt ?? "";
        position.value = board?.position || "";
        cell.value = target?.cell ?? "";
        byId("review-position-count").textContent = board ? "/ " + board.targetCount : "";
        byId("review-sheet").hidden = session?.document.kind !== 1;
        byId("review-range").textContent = board ? board.messageCount
            ? "第 " + (board.offset + 1) + "–" + (board.offset + board.messages.length) + " 条"
            : "暂无批注" : "";
        entries.replaceChildren(...(board?.messages ?? []).map(message => {
            const article = document.createElement("article");
            const author = document.createElement("strong");
            author.textContent = message.author;
            const meta = document.createElement("small");
            const date = message.createdAt ? " · " + new Date(message.createdAt).toLocaleString() : "";
            const kind = ["便笺", "高亮", "下划线", "手绘", "图章"][message.pdfMarkup?.kind];
            meta.textContent = " · " + (message.isReply ? "回复" : kind ?? "批注") + date + (message.isResolved ? " · 已解决" : "");
            const text = document.createElement("p");
            text.textContent = message.body;
            const respond = document.createElement("button");
            respond.type = "button";
            respond.textContent = "回复";
            respond.setAttribute("aria-label", "回复此批注");
            respond.addEventListener("click", () => {
                if (busy || pending) return;
                reply = message.threadId;
                controls();
                body.focus();
            });
            article.append(author, meta);
            if (message.body) article.append(text);
            if (message.canReply !== false) article.append(respond);
            return article;
        }));
        controls();
    }

    function controls() {
        for (const action of actions) button(action).disabled = busy;
        for (const respond of byId("review-messages").querySelectorAll("button")) respond.disabled = busy || !!pending;
        button("prev").disabled = busy || !!pending || !(board?.position > 1);
        button("next").disabled = busy || !!pending || !(board?.position < board?.targetCount);
        button("jump").disabled = busy || !!pending || !board?.targetCount;
        button("locate").disabled = busy || !!pending || !board?.target;
        button("earlier").hidden = board?.previousOffset == null;
        button("later").hidden = board?.nextOffset == null;
        button("earlier").disabled = button("later").disabled = busy || !!pending;
        button("cancel").hidden = !reply || session?.document.kind === 1;
        button("cancel").disabled = busy || !!pending;
        byId("review-reply").hidden = !thread();
        byId("review-body-label").textContent = board?.target?.pdfPageNumber && !thread() ? "本页便笺" : "批注内容";
        byId("review-quote-field").hidden = session?.document.kind !== 0 || !!thread() || !board?.target;
        button("post").disabled = busy || !pending && (!board?.target?.canPost || !body.value.trim() ||
            Number(position.value) !== board.position || !!board.target.cell && cell.value.trim().toUpperCase() !== board.target.cell);
        button("post").textContent = pending ? "重试提交" : thread() ? "发送回复" : "发布批注";
    }

    async function run(operation) {
        if (busy || !session) return;
        const active = session;
        busy = true;
        status.textContent = "";
        controls();
        try { await operation(); }
        catch (error) {
            if (session !== active) return;
            if (error.code === "SHARE_UNAVAILABLE" || error.code === "SHARE_PERMISSION_DENIED") {
                pending = undefined;
                board = undefined;
                reply = undefined;
                render();
            }
            status.textContent = error.message || "服务连接中断，草稿已保留。";
        } finally {
            if (session === active) {
                busy = false;
                controls();
            }
        }
    }

    async function post() {
        const active = session;
        const boardAtSend = board;
        pending ??= { baseRevision: board.revision, idempotencyKey: crypto.randomUUID(), targetId: board.target.id,
            body: body.value.trim(), cell: board.target.cell, threadId: thread(),
            quote: byId("review-quote-field").hidden ? null : quote.value.trim(),
            pdfPlacement: board.target.pdfPageNumber ? { pageNumber: board.target.pdfPageNumber } : undefined };
        const submitted = pending;
        let receipt;
        try {
            receipt = await (await request(active, "/review", { method: "POST",
                headers: { "Content-Type": "application/json" }, body: JSON.stringify(submitted) })).json();
        } catch (error) {
            if (active !== session) return;
            if (["INVALID_ARGUMENT", "REVISION_CONFLICT", "SHARE_REVIEW_UNSUPPORTED"].includes(error.code)) pending = undefined;
            if (error.code === "REVISION_CONFLICT") throw new Error("文档已更新。草稿已保留，刷新批注后请确认位置。");
            throw error;
        }
        if (session !== active) return;
        pending = undefined;
        if (body.value.trim() === submitted.body) body.value = "";
        if (quote.value.trim() === submitted.quote) quote.value = "";
        reply = undefined;
        try {
            await load(boardAtSend.position, boardAtSend.target.cell, submitted.threadId ? boardAtSend.offset : boardAtSend.messageCount);
            if (active === session && submitted.pdfPlacement) await refreshPreview();
            if (active === session) status.textContent = "已提交批注，修订 " + receipt.revision + "。";
        } catch (error) {
            if (error.code === "SHARE_UNAVAILABLE" || error.code === "SHARE_PERMISSION_DENIED") throw error;
            if (active === session) status.textContent = "批注已提交至修订 " + receipt.revision + "，请刷新列表。";
        }
    }

    button("toggle").addEventListener("click", () => panel.hidden ? open() : setVisible(false));
    button("prev").addEventListener("click", () => run(() => load(board.position - 1, null, 0)));
    button("next").addEventListener("click", () => run(() => load(board.position + 1, null, 0)));
    button("jump").addEventListener("click", () => run(() => {
        const value = Number(position.value);
        if (!Number.isInteger(value) || value < 1 || value > board.targetCount) throw new Error("请输入有效的位置序号。");
        return load(value, null, 0);
    }));
    button("locate").addEventListener("click", () => run(() => load(board.position, cell.value, 0)));
    button("earlier").addEventListener("click", () => run(() => load(board.position, board.target.cell, board.previousOffset)));
    button("later").addEventListener("click", () => run(() => load(board.position, board.target.cell, board.nextOffset)));
    button("refresh").addEventListener("click", () => run(() => load(board?.position || 1, board?.target?.cell, board?.offset ?? 0)));
    button("cancel").addEventListener("click", () => { reply = undefined; controls(); });
    byId("review-form").addEventListener("submit", event => {
        event.preventDefault();
        if (!button("post").disabled) run(post);
    });
    for (const input of [position, body, cell]) input.addEventListener("input", controls);
    window.addEventListener("beforeunload", event => {
        if (body.value.trim() || pending) { event.preventDefault(); event.returnValue = ""; }
    });
    return { setDocument, suspend, open, updatePreview, presencePosition,
        confirmLeave: () => !(body.value.trim() || pending) || window.confirm("此文档有待提交的批注。要离开审阅吗？") };
}
