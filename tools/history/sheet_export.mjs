// Downloads a Google Sheet's xlsx export with the signed-in Chrome's session.
// usage: node sheet_export.mjs <sheetId> <outPath>
import { writeFileSync } from "node:fs";

const PORT = process.env.CDP_PORT || "9333";
const [sheetId, outPath] = process.argv.slice(2);
const targets = await (await fetch(`http://127.0.0.1:${PORT}/json`)).json();
const page = targets.find((t) => t.type === "page" && t.url.includes("docs.google.com"))
	?? targets.find((t) => t.type === "page");
const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
const cookies = await new Promise((resolve) =>
{
	ws.onmessage = (m) =>
	{
		const d = JSON.parse(m.data);
		if (d.id === 1) resolve(d.result.cookies);
	};
	ws.send(JSON.stringify({ id: 1, method: "Network.getCookies", params: { urls: ["https://docs.google.com/"] } }));
});
ws.close();
const cookie = cookies.map((c) => `${c.name}=${c.value}`).join("; ");
let url = `https://docs.google.com/spreadsheets/d/${sheetId}/export?format=xlsx`;
let res;
for (let hop = 0; hop < 6; hop++)
{
	const host = new URL(url).host;
	const headers = host === "docs.google.com" ? { cookie } : {};
	res = await fetch(url, { headers, redirect: "manual" });
	if (res.status >= 300 && res.status < 400)
	{
		url = new URL(res.headers.get("location"), url).href;
		continue;
	}
	break;
}
if (!res.ok) { console.error(`export failed: ${res.status}`); process.exit(1); }
const buf = Buffer.from(await res.arrayBuffer());
writeFileSync(outPath, buf);
console.log(`${res.status} ${res.headers.get("content-type")} ${buf.length} bytes via ${new URL(url).host}`);
