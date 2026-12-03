"use strict";

const byId = id => document.getElementById(id);
const address = location.href;
const key = location.hash.slice(1);
history.replaceState(null, "", location.pathname);
const api = new URL("../v1/shared", location.href);
let grant;
let previewUrl;

function status(message) {
    byId("status").textContent = message;
}

async function request(path, options = {}) {
    const headers = new Headers(options.headers);
    if (grant) headers.set("Authorization", "Bearer " + grant.ticket);
    const response = await fetch(api.href + path, { ...options, headers, cache: "no-store", redirect: "error", referrerPolicy: "no-referrer" });
    if (response.ok) return response;
    const diagnostic = await response.json().catch(() => null);
    if (grant && response.status === 401) {
        grant = undefined;
        clearPreview();
        byId("viewer").hidden = true;
        byId("unlock").hidden = false;
    }
    throw new Error(diagnostic?.message ?? (response.status === 429 ? "请求太频繁，请稍后重试。" : "无法打开共享文件。"));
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
    clearPreview();
    status("正在准备预览…");
    for (let attempt = 0; attempt < 60; attempt++) {
        const result = await (await request("/preview", { method: "POST" })).json();
        if (result.state === "Succeeded" || result.state === "SucceededWithWarnings") {
            const content = await request("/preview/" + result.revision);
            previewUrl = URL.createObjectURL(await content.blob());
            byId("document").src = previewUrl;
            byId("document").hidden = false;
            byId("revision").textContent = "修订 " + result.revision;
            status("");
            return;
        }
        if (result.state === "Failed" || result.state === "Cancelled") throw new Error(result.error?.message ?? "预览生成失败。");
        await new Promise(resolve => setTimeout(resolve, 1000));
    }
    status("预览仍在生成，可再次加载。");
}

if (!/^[\w-]{107}$/.test(key)) {
    byId("continue").disabled = true;
    status("请从文件所有者提供的完整链接进入。");
}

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
            grant = await (await request("/open", {
                method: "POST", headers, body: JSON.stringify({ key, password: password || null })
            })).json();
            const item = grant.document;
            byId("title").textContent = item.name;
            byId("revision").textContent = "修订 " + item.version.revision;
            byId("download").hidden = !item.canDownload;
            byId("copy").hidden = item.access === 0;
            byId("unlock").hidden = true;
            byId("viewer").hidden = false;
            await run(byId("preview"), loadPreview);
        } finally { delete headers.Authorization; }
    });
});

byId("preview").addEventListener("click", () => run(byId("preview"), loadPreview));
byId("download").addEventListener("click", () => run(byId("download"), async () => {
    const info = await (await request("")).json();
    const response = await request("/artifact");
    const url = URL.createObjectURL(await response.blob());
    const file = document.createElement("a");
    file.href = url;
    file.download = info.version.name;
    file.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}));
byId("copy").addEventListener("click", () => run(byId("copy"), async () => {
    await navigator.clipboard.writeText(address);
    status("链接已复制。在 Jalium Works 的「文件空间 → 打开共享链接」中粘贴。");
}));
window.addEventListener("pagehide", clearPreview);
