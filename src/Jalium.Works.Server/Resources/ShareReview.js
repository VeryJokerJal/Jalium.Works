"use strict";

function createSharedReview(byId, request, showPdfPage, refreshPreview) {
    const panel = byId("review-panel");
    const status = byId("review-status");
    const body = byId("review-body");
    const quote = byId("review-quote");
    const repairQuote = byId("review-repair-quote");
    const mentionList = byId("review-mention-list");
    const taskForm = byId("review-task");
    const taskTitle = byId("review-task-title");
    const taskAssignee = byId("review-task-assignee");
    const taskDue = byId("review-task-due");
    const mentionLimit = 8;
    const mentions = new Set();
    const position = byId("review-position");
    const cell = byId("review-cell");
    const actions = ["prev", "next", "jump", "locate", "earlier", "later", "refresh", "post", "cancel",
        "detached", "start-repair", "repair-anchor", "cancel-repair", "mention"];
    const button = name => byId("review-" + name);
    let documentId, session, board, reply, pending, preview, repairing, repairRequest;
    let busy = false, documentPosition = 1, mentionsOpen = false;
    let taskOrigin, pendingTask, taskSourceChanged;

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
        documentPosition = 1;
        clearRepair();
        clearMentions();
        clearTask();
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
        clearRepair();
        clearMentions();
        clearTask();
        render();
        status.textContent = message ?? "";
        if (!message) setVisible(false);
        button("toggle").hidden = true;
    }

    function presencePosition() {
        const target = board?.target;
        if (!session || panel.hidden || !target || board.isDetached || board.revision !== preview) return undefined;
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

    async function load(target, address, offset, detached = board?.isDetached === true) {
        const active = session;
        const path = new URLSearchParams({ position: String(target), offset: String(offset) });
        if (address) path.set("cell", address);
        if (detached) path.set("detached", "true");
        const next = await (await request(active, "/review?" + path)).json();
        if (active !== session) return;
        if (board?.isDetached !== next.isDetached || board?.target?.id !== next.target?.id || board?.target?.cell !== next.target?.cell)
            reply = undefined;
        board = next;
        if (!board.canMention && !board.isDetached && !repairing) clearMentions();
        if (!board.isDetached) documentPosition = Math.max(1, board.position);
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
            const rowActions = document.createElement("div");
            rowActions.className = "review-thread-actions";
            if (message.canReply !== false) rowActions.append(respond);
            if (board.canManageThreads && !board.isDetached && !message.isReply && target) {
                const change = { baseRevision: board.revision, idempotencyKey: crypto.randomUUID(), targetId: target.id,
                    threadId: message.threadId, resolved: !message.isResolved, cell: target.cell };
                const resolve = document.createElement("button");
                resolve.type = "button";
                resolve.textContent = message.isResolved ? "重开线程" : "解决线程";
                resolve.dataset.reviewThread = message.threadId;
                resolve.addEventListener("click", async () => {
                    await run(() => updateThread("/review/resolution", change, change.resolved ? "已解决线程" : "已重开线程"));
                    Array.from(entries.querySelectorAll("[data-review-thread]"))
                        .find(action => action.dataset.reviewThread === message.threadId)?.focus();
                });
                rowActions.append(resolve);
            }
            if (board.canAssignTasks && target && !message.isReply) {
                const assign = document.createElement("button");
                assign.type = "button";
                assign.textContent = "分派任务";
                assign.setAttribute("aria-label", "从此批注分派任务");
                assign.setAttribute("aria-controls", "review-task");
                assign.dataset.reviewTaskThread = message.threadId;
                assign.addEventListener("click", async () => {
                    await run(() => startTask(message));
                    if (taskOrigin) taskTitle.focus();
                });
                if (message.openTasks > 0) {
                    const count = document.createElement("small");
                    count.textContent = message.openTasks + " 项待办";
                    rowActions.append(count);
                }
                rowActions.append(assign);
            }
            article.append(author, meta);
            if (message.body) article.append(text);
            if (rowActions.childElementCount) article.append(rowActions);
            return article;
        }));
        controls();
    }

    function controls() {
        for (const action of actions) button(action).disabled = busy;
        const assigning = !!taskOrigin;
        for (const action of byId("review-messages").querySelectorAll("button"))
            action.disabled = busy || !!pending || !!repairing || assigning;
        button("prev").disabled = busy || !!pending || !(board?.position > 1);
        button("next").disabled = busy || !!pending || !(board?.position < board?.targetCount);
        button("jump").disabled = busy || !!pending || !board?.targetCount;
        button("locate").disabled = busy || !!pending || !board?.target;
        button("earlier").hidden = board?.previousOffset == null;
        button("later").hidden = board?.nextOffset == null;
        button("earlier").disabled = button("later").disabled = busy || !!pending;
        button("cancel").hidden = !reply || session?.document.kind === 1;
        button("cancel").disabled = busy || !!pending;
        byId("review-anchor-actions").hidden = !!repairing || !(board?.isDetached || board?.detachedThreadCount);
        button("detached").disabled = busy || !!pending;
        button("detached").textContent = board?.isDetached ? "返回文档位置" : "失去定位（" + (board?.detachedThreadCount ?? 0) + "）";
        button("start-repair").hidden = !(board?.isDetached && board?.target && board.canManageThreads);
        button("start-repair").disabled = busy || !!pending;
        byId("review-repair").hidden = !repairing;
        button("repair-anchor").disabled = busy || !repairing || !board?.canManageThreads || !board?.target ||
            Number(position.value) !== board.position;
        byId("review-form").hidden = !!(board?.isDetached || repairing || assigning);
        taskForm.hidden = !assigning;
        for (const input of [taskTitle, taskAssignee, taskDue]) input.disabled = busy || !!pendingTask;
        button("task-cancel").disabled = busy;
        button("task-submit").textContent = pendingTask ? "重试分派" : "分派任务";
        button("task-submit").disabled = !assigning || busy || taskSourceChanged ||
            !pendingTask && (!taskTitle.value.trim() || !taskAssignee.value);
        if (assigning) for (const action of ["prev", "next", "jump", "locate", "earlier", "later", "refresh", "detached", "start-repair"])
            button(action).disabled = true;
        byId("review-reply").hidden = !thread();
        byId("review-body-label").textContent = board?.target?.pdfPageNumber && !thread() ? "本页便笺" : "批注内容";
        byId("review-quote-field").hidden = session?.document.kind !== 0 || !!thread() || !board?.target;
        button("post").disabled = busy || !!repairing || !pending && (!board?.target?.canPost || !body.value.trim() ||
            Number(position.value) !== board.position || !!board.target.cell && cell.value.trim().toUpperCase() !== board.target.cell);
        button("post").textContent = pending ? "重试提交" : thread() ? "发送回复" : "发布批注";
        button("mention").hidden = !board?.canMention;
        button("mention").disabled = busy || !!pending;
        button("mention").setAttribute("aria-expanded", String(mentionsOpen));
        button("mention").textContent = mentions.size ? "提及（" + mentions.size + "）" : "提及";
        byId("review-mention-picker").hidden = !(board?.canMention && mentionsOpen);
        for (const input of mentionList.querySelectorAll("input"))
            input.disabled = busy || !!pending || !input.checked && mentions.size >= mentionLimit;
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
                clearRepair();
                clearMentions();
                clearTask();
                render();
            }
            status.textContent = error.message || "服务连接中断。可重试或刷新批注确认当前状态。";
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
            mentionedSubjects: board.canMention && mentions.size ? [...mentions] : undefined,
            pdfPlacement: board.target.pdfPageNumber ? { pageNumber: board.target.pdfPageNumber } : undefined };
        const submitted = pending;
        let receipt;
        try {
            receipt = await (await request(active, "/review", { method: "POST",
                headers: { "Content-Type": "application/json" }, body: JSON.stringify(submitted) })).json();
        } catch (error) {
            if (active !== session) return;
            if (error.code === "REVIEW_RECIPIENT_UNAVAILABLE") {
                pending = undefined;
                await load(boardAtSend.position, boardAtSend.target.cell, boardAtSend.offset);
                if (active === session && board.canMention) await loadMentionChoices(active);
                throw new Error("提及名单已更新。请确认收件人后重新发送。");
            }
            if (["INVALID_ARGUMENT", "REVISION_CONFLICT", "SHARE_REVIEW_UNSUPPORTED"].includes(error.code)) pending = undefined;
            if (error.code === "REVISION_CONFLICT") throw new Error("文档已更新。草稿已保留，刷新批注后请确认位置。");
            throw error;
        }
        if (session !== active) return;
        pending = undefined;
        if (body.value.trim() === submitted.body) body.value = "";
        if (quote.value.trim() === submitted.quote) quote.value = "";
        clearMentions();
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

    function clearRepair() {
        repairing = undefined;
        repairRequest = undefined;
        repairQuote.value = "";
    }

    async function startRepair() {
        const active = session;
        const targetThread = board.target.id;
        await load(documentPosition, null, 0, false);
        if (active !== session) return;
        repairing = targetThread;
        controls();
    }

    function repairAnchor() {
        const target = board.target.id;
        const quote = repairQuote.value;
        if (repairRequest?.baseRevision !== board.revision || repairRequest.targetId !== target ||
            repairRequest.threadId !== repairing || repairRequest.quote !== quote)
            repairRequest = { baseRevision: board.revision, idempotencyKey: crypto.randomUUID(),
                targetId: target, threadId: repairing, quote };
        return updateThread("/review/anchor", repairRequest, "已重新定位批注");
    }

    async function updateThread(path, change, confirmation) {
        const active = session;
        const boardAtSend = board;
        const receipt = await (await request(active, path, { method: "POST",
            headers: { "Content-Type": "application/json" }, body: JSON.stringify(change) })).json();
        if (active !== session) return;
        if (path === "/review/anchor") clearRepair();
        try {
            await load(boardAtSend.position, boardAtSend.target.cell, boardAtSend.offset);
            if (active === session) status.textContent = confirmation + "，修订 " + receipt.revision + "。";
        } catch (error) {
            if (error.code === "SHARE_UNAVAILABLE" || error.code === "SHARE_PERMISSION_DENIED") throw error;
            if (active === session) status.textContent = confirmation + "，修订 " + receipt.revision + "。请刷新列表。";
        }
    }

    function clearMentions() {
        mentions.clear();
        mentionsOpen = false;
        mentionList.replaceChildren();
    }

    async function loadMentionChoices(active) {
        const available = await (await request(active, "/review/recipients")).json();
        if (active !== session) return;
        const availableIds = new Set(available.recipients.map(person => person.subjectId));
        for (const subject of mentions) if (!availableIds.has(subject)) mentions.delete(subject);
        mentionList.replaceChildren(...available.recipients.map(person => {
            const label = document.createElement("label");
            const checkbox = document.createElement("input");
            checkbox.type = "checkbox";
            checkbox.checked = mentions.has(person.subjectId);
            checkbox.addEventListener("change", () => {
                if (checkbox.checked) mentions.add(person.subjectId);
                else mentions.delete(person.subjectId);
                controls();
            });
            const name = document.createElement("span");
            name.textContent = person.name;
            label.append(checkbox, name);
            return label;
        }));
        byId("review-mention-empty").hidden = available.recipients.length !== 0;
        mentionsOpen = true;
        controls();
    }

    function clearTask() {
        taskOrigin = undefined;
        pendingTask = undefined;
        taskSourceChanged = false;
        taskTitle.value = "";
        taskDue.value = "";
        taskAssignee.replaceChildren();
    }

    function focusTaskThread(threadId) {
        Array.from(byId("review-messages").querySelectorAll("[data-review-task-thread]"))
            .find(action => action.dataset.reviewTaskThread === threadId)?.focus();
    }

    async function loadTaskAssignees(active) {
        const available = await (await request(active, "/review/recipients")).json();
        if (active !== session) return;
        taskAssignee.replaceChildren(new Option("选择负责人", ""));
        if (available.self) taskAssignee.add(new Option("我 · " + available.self.name, available.self.subjectId));
        for (const person of available.recipients) taskAssignee.add(new Option(person.name, person.subjectId));
    }

    async function startTask(message) {
        const active = session;
        const origin = { baseRevision: board.revision, anchor: { position: board.position, targetId: board.target.id,
            threadId: message.threadId, cell: board.target.cell, offset: board.offset } };
        await loadTaskAssignees(active);
        if (active !== session) return;
        taskOrigin = origin;
        taskTitle.value = message.body.replace(/[\s\u0000-\u001f\u007f-\u009f]+/gu, " ").trim().slice(0, 160).replace(/[\uD800-\uDBFF]$/u, "");
    }

    async function assignTask() {
        const active = session;
        pendingTask ??= { ...taskOrigin, idempotencyKey: crypto.randomUUID(), assigneeId: taskAssignee.value,
            title: taskTitle.value.trim(), due: taskDue.value || null };
        const submitted = pendingTask;
        let accepted;
        try {
            accepted = await (await request(active, "/review/tasks", { method: "POST",
                headers: { "Content-Type": "application/json" }, body: JSON.stringify(submitted) })).json();
        } catch (error) {
            if (active !== session) return;
            if (error.code === "REVIEW_RECIPIENT_UNAVAILABLE") {
                pendingTask = undefined;
                await loadTaskAssignees(active);
                if (active === session) status.textContent = "负责人名单已更新，请重新选择。";
                return;
            }
            if (error.code === "REVISION_CONFLICT" || error.code === "REVIEW_TASK_SOURCE_UPDATED") {
                pendingTask = undefined;
                taskSourceChanged = true;
                status.textContent = "批注位置已更新。请取消、刷新批注并重新选择任务来源。";
                return;
            }
            if (error.code === "INVALID_ARGUMENT") pendingTask = undefined;
            throw error;
        }
        if (active !== session) return;
        clearTask();
        try {
            await load(submitted.anchor.position, submitted.anchor.cell, submitted.anchor.offset);
            if (active === session) status.textContent = "任务已分派，关联修订 " + accepted.source.revision + "。";
        } catch (error) {
            if (error.code === "SHARE_UNAVAILABLE" || error.code === "SHARE_PERMISSION_DENIED") throw error;
            if (active === session) status.textContent = "任务已分派。请刷新批注列表。";
        }
    }

    function hasDraft() {
        return body.value.trim() || pending || mentions.size || repairRequest || repairQuote.value.trim() || taskOrigin;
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
    button("mention").addEventListener("click", () => run(async () => {
        if (mentionsOpen) mentionsOpen = false;
        else await loadMentionChoices(session);
    }));
    button("detached").addEventListener("click", () => run(() =>
        load(board.isDetached ? documentPosition : 1, null, 0, !board.isDetached)));
    button("start-repair").addEventListener("click", async () => {
        await run(startRepair);
        if (repairing) repairQuote.focus();
    });
    button("cancel-repair").addEventListener("click", () => { clearRepair(); controls(); });
    byId("review-repair").addEventListener("submit", event => {
        event.preventDefault();
        if (!button("repair-anchor").disabled) run(repairAnchor);
    });
    byId("review-form").addEventListener("submit", event => {
        event.preventDefault();
        if (!button("post").disabled) run(post);
    });
    taskForm.addEventListener("submit", async event => {
        event.preventDefault();
        if (button("task-submit").disabled || !taskOrigin) return;
        const threadId = taskOrigin.anchor.threadId;
        await run(assignTask);
        if (!taskOrigin) focusTaskThread(threadId);
    });
    button("task-cancel").addEventListener("click", () => {
        if (!taskOrigin) return;
        const threadId = taskOrigin.anchor.threadId;
        clearTask();
        controls();
        focusTaskThread(threadId);
    });
    for (const input of [position, body, cell, taskTitle, taskAssignee]) input.addEventListener("input", controls);
    window.addEventListener("beforeunload", event => {
        if (hasDraft()) { event.preventDefault(); event.returnValue = ""; }
    });
    return { setDocument, suspend, open, updatePreview, presencePosition,
        confirmLeave: () => !hasDraft() || window.confirm("此文档有待提交的审阅内容。要离开审阅吗？") };
}
