"use strict";

const byId = id => document.getElementById(id);
const address = location.href;
const fragment = location.hash.slice(1);
const folderLink = fragment.startsWith("folder.");
const key = folderLink ? fragment.slice("folder.".length) : fragment;
history.replaceState(null, "", location.pathname);
const api = new URL("../v1/shared", location.href);
const folderApi = new URL("../v1/shared-folder", location.href);
const sessionId = crypto.randomUUID();
let grant;
let folderGrant;
let folderSnapshot;
let path = [];
let fileRequest = 0;
let openingFile = false;
let previewRequest = 0;
let previewUrl;
let previewRevision;
let pdfPage = 1;
const sharedRequest = (active, path, options) => request(api, path, options, active.ticket);
const review = createSharedReview(byId, sharedRequest, showPdfPage, loadPreview);
const presence = createSharedPresence(byId, sharedRequest, review.presencePosition, () => previewRevision, showPdfPage);

function previewAddress() {
    return grant?.document.kind === 3 ? previewUrl + "#page=" + pdfPage : previewUrl;
}

function showPdfPage(page) {
    if (page === pdfPage) return;
    pdfPage = page;
    if (previewUrl) byId("document").src = previewAddress();
}

function status(message) {
    byId("status").textContent = message;
}

async function request(target, suffix, options = {}, ticket) {
    const headers = new Headers(options.headers);
    if (ticket) headers.set("Authorization", "Bearer " + ticket);
    const response = await fetch(target.href + suffix, { ...options, headers, cache: "no-store", redirect: "error", referrerPolicy: "no-referrer" });
    if (response.ok) return response;
    const diagnostic = await response.json().catch(() => null);
    const message = diagnostic?.message ?? (response.status === 429 ? "请求太频繁，请稍后重试。" : "无法打开共享文件。");
    const blockedFolder = ticket === folderGrant?.ticket && diagnostic?.code === "SHARE_UNAVAILABLE";
    if (ticket && ticket === grant?.ticket && diagnostic?.code === "SHARE_UNAVAILABLE") {
        previewRequest++;
        clearPreview();
        review.suspend(diagnostic.message);
        presence.suspend();
        status(diagnostic.message);
    }
    if (ticket && (blockedFolder || response.status === 401 && (ticket === grant?.ticket || ticket === folderGrant?.ticket))) {
        grant = undefined;
        folderGrant = undefined;
        folderSnapshot = undefined;
        path = [];
        clearPreview();
        review.suspend();
        presence.suspend();
        byId("folder-viewer").hidden = true;
        byId("viewer").hidden = true;
        byId("unlock").hidden = false;
        status(message);
    }
    const error = new Error(message);
    error.code = diagnostic?.code;
    throw error;
}

async function run(button, operation) {
    if (button.disabled) return;
    button.disabled = true;
    status("");
    try { await operation(); }
    catch (error) { status(error.message || "服务连接失败。"); }
    finally { button.disabled = false; }
}

function clearPreview() {
    byId("document").removeAttribute("src");
    byId("document").hidden = true;
    if (previewUrl) URL.revokeObjectURL(previewUrl);
    previewUrl = undefined;
}

async function loadPreview() {
    const session = grant;
    if (!session) return;
    const serial = ++previewRequest;
    clearPreview();
    status("正在准备预览…");
    for (let attempt = 0; attempt < 60; attempt++) {
        const result = await (await request(api, "/preview", { method: "POST" }, session.ticket)).json();
        if (session !== grant || serial !== previewRequest) return;
        if (result.state === "Succeeded" || result.state === "SucceededWithWarnings") {
            const content = await request(api, "/preview/" + result.revision, {}, session.ticket);
            const bytes = await content.blob();
            if (session !== grant || serial !== previewRequest) return;
            previewUrl = URL.createObjectURL(bytes);
            byId("document").src = previewAddress();
            byId("document").hidden = false;
            byId("revision").textContent = "修订 " + result.revision;
            previewRevision = result.revision;
            review.updatePreview(previewRevision);
            status("");
            return;
        }
        if (result.state === "Failed" || result.state === "Cancelled") throw new Error(result.error?.message ?? "预览生成失败。");
        await new Promise(resolve => setTimeout(resolve, 1000));
    }
    status("预览仍在生成，可再次加载。");
}

function capacityReadOnly(document) {
    return document?.access === 0 && document.capacity?.requestedAccess > 0;
}

function releaseAdmission(session) {
    if (!session?.document.capacity) return Promise.resolve();
    return request(api, "/admission", { method: "DELETE", keepalive: true, signal: AbortSignal.timeout(2500) },
        session.ticket).catch(() => {});
}

async function closeDocument() {
    const active = grant;
    grant = undefined;
    ++previewRequest;
    review.setDocument(null, null);
    presence.suspend();
    clearPreview();
    byId("viewer").hidden = true;
    await releaseAdmission(active);
}

async function showDocument(session) {
    grant = session;
    pdfPage = 1;
    previewRevision = session.document.version.revision;
    review.setDocument(session, previewRevision);
    const item = session.document;
    const limited = capacityReadOnly(item);
    byId("capacity-note").hidden = !limited;
    byId("capacity-note").textContent = limited ? "当前协作名额已满，已获得只读访问。" : "";
    byId("capacity-retry").hidden = !limited;
    byId("title").textContent = item.name;
    byId("revision").textContent = "修订 " + item.version.revision;
    byId("download").hidden = !item.canDownload;
    byId("copy").hidden = item.access === 0;
    byId("folder-back").hidden = !folderGrant;
    byId("unlock").hidden = true;
    byId("folder-viewer").hidden = true;
    byId("viewer").hidden = false;
    presence.setDocument(session);
    if (item.access === 1) await Promise.all([loadPreview(), review.open()]);
    else await loadPreview();
}

async function refreshFolder() {
    const session = folderGrant;
    const snapshot = await (await request(folderApi, "", {}, session.ticket)).json();
    if (session !== folderGrant) return;
    folderSnapshot = snapshot;
    const parentIds = new Map(snapshot.subfolders.map(folder => [folder.id, folder.parentId]));
    let depth = 1;
    if (path[0] === snapshot.folder.folderId)
        while (depth < path.length && parentIds.get(path[depth]) === path[depth - 1]) depth++;
    path = [snapshot.folder.folderId, ...path.slice(1, depth)];
    renderFolder();
}

function renderFolder() {
    fileRequest++;
    const current = path.at(-1);
    const { folder, subfolders, files } = folderSnapshot;
    const names = new Map(subfolders.map(entry => [entry.id, entry.name]));
    names.set(folder.folderId, folder.name);
    byId("folder-title").textContent = folder.name;
    const rights = ["可查看", "可查看和通过 SDK 评论", "可编辑"][folder.access] ?? "可查看";
    byId("folder-rights").textContent = folder.canDownload ? rights + " · 可下载文件" : rights;
    byId("folder-path").textContent = path.map(id => names.get(id)).join(" / ");
    byId("folder-path").hidden = path.length <= 1;
    byId("folder-up").disabled = path.length <= 1;
    byId("folder-copy").hidden = folder.access === 0;
    const entries = byId("folder-entries");
    entries.replaceChildren();
    for (const child of subfolders.filter(entry => entry.parentId === current)) {
        const row = folderEntry(child.name, "文件夹");
        row.addEventListener("click", () => { path.push(child.id); renderFolder(); });
        entries.append(row);
    }
    for (const file of files.filter(entry => entry.folderId === current)) {
        const row = folderEntry(file.name, "修订 " + file.revision);
        row.addEventListener("click", () => run(row, () => openFolderFile(file.documentId)));
        entries.append(row);
    }
    if (entries.childElementCount === 0) {
        const empty = document.createElement("p");
        empty.textContent = "此文件夹暂无可访问的文件。";
        entries.append(empty);
    }
    byId("unlock").hidden = true;
    byId("viewer").hidden = true;
    byId("folder-viewer").hidden = false;
}

async function openFolderFile(id) {
    const owner = folderGrant;
    if (!owner || openingFile) return;
    const serial = ++fileRequest;
    openingFile = true;
    try {
        const opened = await (await request(folderApi, "/files/" + encodeURIComponent(id),
            { method: "POST" }, owner.ticket)).json();
        if (serial === fileRequest && owner === folderGrant) await showDocument(opened);
        else await releaseAdmission(opened);
    } finally { openingFile = false; }
}

function folderEntry(name, detail) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = "entry";
    const title = document.createElement("span");
    title.textContent = name;
    const summary = document.createElement("span");
    summary.textContent = detail;
    button.append(title, summary);
    return button;
}

if (!/^[\w-]{107}$/.test(key)) {
    byId("continue").disabled = true;
    status("请从文件所有者提供的完整链接进入。");
}
if (folderLink) byId("unlock").querySelector("h1").textContent = "打开共享文件夹";

byId("unlock").addEventListener("submit", event => {
    event.preventDefault();
    run(byId("continue"), async () => {
        const headers = { "Content-Type": "application/json" };
        const account = byId("account").value.trim();
        if (account) headers.Authorization = "Bearer " + account;
        const password = byId("password").value;
        byId("password").value = "";
        byId("account").value = "";
        try {
            const session = await (await request(folderLink ? folderApi : api, "/open", {
                method: "POST", headers, body: JSON.stringify({ key, password: password || null, sessionId })
            })).json();
            if (folderLink) {
                folderGrant = session;
                await refreshFolder();
            } else {
                await showDocument(session);
            }
        } finally { delete headers.Authorization; }
    });
});

byId("preview").addEventListener("click", () => run(byId("preview"), loadPreview));
byId("download").addEventListener("click", () => run(byId("download"), async () => {
    const active = grant;
    const info = await (await request(api, "", {}, active.ticket)).json();
    const response = await request(api, "/artifact", {}, active.ticket);
    const bytes = await response.blob();
    if (active !== grant) return;
    const url = URL.createObjectURL(bytes);
    const file = document.createElement("a");
    file.href = url;
    file.download = info.version.name;
    file.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}));
for (const id of ["copy", "folder-copy"]) {
    byId(id).addEventListener("click", () => run(byId(id), async () => {
        await navigator.clipboard.writeText(address);
        status("链接已复制。在 Jalium Works 的「文件空间 → 打开共享链接」中粘贴。");
    }));
}
byId("folder-up").addEventListener("click", () => {
    if (path.length <= 1) return;
    path.pop();
    renderFolder();
});
byId("folder-refresh").addEventListener("click", () => run(byId("folder-refresh"), refreshFolder));
byId("folder-back").addEventListener("click", () => run(byId("folder-back"), async () => {
    if (!review.confirmLeave()) return;
    await closeDocument();
    await refreshFolder();
}));
byId("capacity-retry").addEventListener("click", () => run(byId("capacity-retry"), async () => {
    const active = grant;
    if (!capacityReadOnly(active?.document) || !review.confirmLeave()) return;
    await closeDocument();
    if (folderGrant) {
        renderFolder();
        await openFolderFile(active.document.documentId);
    } else {
        byId("unlock").hidden = false;
        byId("continue").focus();
    }
}));
window.addEventListener("pagehide", event => {
    previewRequest++;
    clearPreview();
    presence.suspend();
    if (!event.persisted) {
        const active = grant;
        grant = undefined;
        void releaseAdmission(active);
    }
});
window.addEventListener("pageshow", event => {
    if (!event.persisted || !grant) return;
    presence.setDocument(grant);
    void loadPreview().catch(error => status(error.message));
});
