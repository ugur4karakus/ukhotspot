const $ = (s, root = document) => root.querySelector(s);
const time = v => v ? new Date(v).toLocaleString("tr-TR", { timeZone: "Europe/Istanbul", dateStyle: "short", timeStyle: "short" }) : "";
const clock = v => new Date(v).toLocaleString("tr-TR", { timeZone: "Europe/Istanbul", dateStyle: "short", timeStyle: "medium" });
const phone = v => v ? `0${v.slice(2, 5)} ${v.slice(5, 8)} ${v.slice(8, 10)} ${v.slice(10)}` : "Bilinmiyor";
const hours = m => m < 60 ? `${m} dakika` : `${m / 60} saat`;
const size = b => b < 1e6 ? `${Math.round(b / 1e3)} KB` : b < 1e9 ? `${(b / 1e6).toFixed(1)} MB` : `${(b / 1e9).toFixed(2)} GB`;
let tab = "home", lastCodes = [], canDrop = false, asking = 0, everyone = false, span = 7, role = "super", limits = [30, 60, 120, 240, 480, 720, 1440];
const picked = new Set(); // Sessions ticked in the list

// Light or dark: the computer's choice unless one is picked here.
const dark = matchMedia("(prefers-color-scheme: dark)");
function mode() { document.documentElement.dataset.theme = localStorage.getItem("mode") || (dark.matches ? "dark" : "light"); }
dark.addEventListener("change", mode); mode();
$("#mode").value = localStorage.getItem("mode") ?? "";
$("#mode").onchange = e => { localStorage.setItem("mode", e.target.value); mode(); };

async function api(path, method = "GET", body) {
  const r = await fetch("/admin/api/" + path, { method, headers: body ? { "Content-Type": "application/json" } : {}, body: body && JSON.stringify(body) });
  if (r.status === 401 && path !== "login") { show(false); throw new Error("Oturum kapandı"); }
  if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error ?? (r.status === 429 ? "Çok fazla deneme. Bir dakika bekleyin." : r.status === 401 ? "Kullanıcı adı veya parola yanlış." : "İşlem yapılamadı."));
  return r.status === 204 ? null : r.json();
}
async function dropSessions(button, question, body) {
  if (!confirm(question)) return;
  const say = text => { $("#sessions .error").textContent = text; }; say(""); button.disabled = true;
  try { await api("sessions/disconnect", "POST", body); await refresh(); } catch (x) { say(x.message); } finally { button.disabled = false; }
}
$("#dropall").onclick = e => dropSessions(e.target, "Bağlı bütün misafirlerin interneti kesilsin mi? Yeniden giriş yapmaları gerekir.", { all: true });
$("#dropsome").onclick = e => dropSessions(e.target, `${picked.size} oturum kapatılsın mı?`, { usernames: [...picked] }).then(() => { picked.clear(); bulk(); });
async function listPicked(list, question, extra) {
  const phones = [...new Set(shown.filter(r => picked.has(r.username) && r.phone).map(r => r.phone))], error = $("#sessions .error"), ok = $("#sessions .notice"); error.textContent = ""; ok.hidden = true;
  if (!phones.length) { error.textContent = "Seçtiklerinizde telefon numarası yok. Hesabı veya bileti kendi sayfasından kapatın."; return; }
  if (!confirm(`${phones.map(phone).join(", ")}\n${question}`)) return;
  try { await api(list, "POST", { phone: phones.join(","), ...extra }); picked.clear(); bulk(); await refresh(); ok.textContent = `${phones.length} numara eklendi.`; ok.hidden = false; } catch (x) { error.textContent = x.message; }
}
$("#blocksome").onclick = () => listPicked("blocked", "Kara listeye alınsın mı? Açık oturum ayrıca kapatılır.", { reason: "Oturum listesinden" });
$("#allowsome").onclick = () => listPicked("allowed", "Beyaz listeye alınsın mı? Bundan sonra onay beklemezler.", { note: "Oturum listesinden" });
let shown = [];
function bulk() { $("#bulk").hidden = !picked.size; $("#bulk span").textContent = `${picked.size} seçili`; $("#dropsome").hidden = !canDrop; $("#blocksome").hidden = $("#allowsome").hidden = role === "hotspot"; }
$("#allpast").onclick = () => { everyone = true; refresh().catch(() => {}); };
for (const b of document.querySelectorAll("[data-days]")) b.onclick = () => { span = +b.dataset.days; refresh().catch(() => {}); };
function show(signedIn) { $("#signin").hidden = signedIn; $("#panel").hidden = !signedIn; }
// Company name and logo, also on the login page.
async function emblem() {
  const r = await fetch("/admin/gorunum"); if (!r.ok) return;
  const b = await r.json(); $("[data-name]").textContent = $("#site").textContent = b.name;
  for (const x of document.querySelectorAll(".emblem")) {
    x.classList.toggle("own", b.logo);
    if (b.logo) x.replaceChildren(Object.assign(new Image(), { src: "/logo?t=" + Date.now(), alt: "" }));
    else { const s = $('nav [data-tab="sessions"] svg').cloneNode(true); x.replaceChildren(s); }
  }
}

// All values go in as text nodes; nothing from the network is parsed as HTML.
const table = (section, rows, columns, empty, part = "") => fill($(`#${section} .table${part}`), rows, columns, empty);
function fill(box, rows, columns, empty) {
  if (!rows.length) { box.textContent = empty; return; }
  const t = document.createElement("table"), head = t.createTHead().insertRow();
  for (const [name] of columns) { const th = document.createElement("th"); th.textContent = name; head.append(th); }
  const body = t.createTBody();
  for (const row of rows) { const tr = body.insertRow(); for (const [, cell] of columns) tr.insertCell().append(cell(row) ?? ""); }
  box.replaceChildren(t);
}
const person = r => { const main = r.phone ? phone(r.phone) : r.person ?? r.username ?? "Bilinmiyor", more = [r.phone && r.person, r.reference && `Ziyaret: ${r.reference}`, r.approvedBy && `Onay: ${r.approvedBy}`].filter(Boolean); if (!more.length) return main; const d = node("span", main); d.append(node("small", more.join(", "))); return d; };
const two = (main, more) => { if (!main || !more) return main ?? more; const d = node("span", main); d.append(node("small", more)); return d; };
const at = v => new Date(v).getTime();
const lasted = ms => { const m = Math.max(0, Math.round(ms / 60000)); return m < 60 ? `${m} dk` : `${Math.floor(m / 60)} sa ${m % 60} dk`; };
const ended = r => r.stop ? time(r.stop) : r.online ? node("span", "Bağlı", { className: "pill ok" }) : "Bilinmiyor";
function node(tag, text, props = {}) { return Object.assign(document.createElement(tag), { textContent: text }, props); }

// One series, so one colour and no legend. The figures are in the reports as tables.
function chart(box, points) {
  const top = Math.max(1, ...points.map(p => p.value)), tip = $("#tip"), max = top <= 4 ? top : Math.ceil(top / 4) * 4;
  const plot = node("div", "", { className: "plot" }), axis = node("div", "", { className: "axis" });
  for (const v of max < 4 ? [max, 0] : [max, max / 2, 0]) { const line = node("span", String(v)); line.style.bottom = v / max * 100 + "%"; axis.append(line); }
  points.forEach((p, i) => {
    const bar = node("div", "", { className: "bar", tabIndex: 0 }), fill = node("i", ""); bar.setAttribute("role", "img"); bar.setAttribute("aria-label", p.tip);
    fill.style.height = p.value ? Math.max(1.5, p.value / max * 100) + "%" : "0"; bar.append(fill);
    if (i % Math.ceil(points.length / 8) === 0) bar.append(node("span", p.label));
    bar.onpointerenter = bar.onfocus = () => { const r = bar.getBoundingClientRect(); tip.textContent = p.tip; tip.hidden = false; tip.style.left = Math.min(innerWidth - tip.offsetWidth - 8, Math.max(8, r.left + r.width / 2 - tip.offsetWidth / 2)) + "px"; tip.style.top = r.top - tip.offsetHeight - 6 + "px"; };
    bar.onpointerleave = bar.onblur = () => { tip.hidden = true; };
    plot.append(bar);
  });
  box.replaceChildren(axis, plot);
}
const isoDay = d => d.toLocaleDateString("sv-SE", { timeZone: "Europe/Istanbul" });

function figures(box, rows) { box.replaceChildren(...rows.map(([k, v]) => { const d = node("div", ""); d.append(node("dt", k), node("dd", String(v))); return d; })); }
const shortDay = d => `${d.slice(8)}.${d.slice(5, 7)}`, trDay = d => d.split("-").reverse().join(".");
// Up to two months day by day, longer ranges month by month. Devices cannot be added up over days, so months name sessions only.
function dayPoints(rows, from, to) {
  const days = []; for (let t = Date.parse(from); t <= Date.parse(to); t += 864e5) days.push(new Date(t).toISOString().slice(0, 10));
  const of = d => rows.find(x => x.label === d) ?? { sessions: 0, devices: 0, bytes: 0 };
  if (days.length <= 62) return days.map(d => { const x = of(d); return { label: shortDay(d), value: x.sessions, tip: `${shortDay(d)}: ${x.sessions} oturum, ${x.devices} cihaz, ${size(x.bytes)}` }; });
  const months = new Map(days.map(d => [d.slice(0, 7), 0])); for (const x of rows) months.set(x.label.slice(0, 7), (months.get(x.label.slice(0, 7)) ?? 0) + x.sessions);
  return [...months].map(([m, value]) => { const label = `${m.slice(5)}.${m.slice(2, 4)}`; return { label, value, tip: `${label}: ${value} oturum` }; });
}
const hourPoints = rows => [...Array(24)].map((_, h) => { const k = String(h).padStart(2, "0"), x = rows.find(x => x.label === k) ?? { sessions: 0, devices: 0, bytes: 0 }; return { label: k, value: x.sessions, tip: `${k}:00: ${x.sessions} oturum, ${x.devices} cihaz, ${size(x.bytes)}` }; });
const eventColumns = [["Zaman", r => clock(r.at)], ["Kişi", r => r.who], ["Adres", r => r.ip], ["Sonuç", r => node("span", r.ok ? "Tamam" : "Reddedildi", { className: r.ok ? "pill ok" : "pill no" })], ["İşlem", r => r.action], ["Ayrıntı", r => r.detail]];
async function approvals() {
  const answer = (r, body) => api("approvals/" + r.id, "POST", body).catch(x => { $("#sessions .error").textContent = x.message; }).then(() => refresh()).catch(() => {}), names = { approved: "Onaylandı", rejected: "Reddedildi", expired: "Yanıtlanmadı" };
  const list = await api("approvals"); $("#waiting").hidden = !list.length; $("#waiting b").textContent = asking;
  table("sessions", list, [["Kişi", person], ["Şube", r => r.site], ["İstedi", r => time(r.created)], ["Durum", r => r.state === "waiting" ? node("span", `Bekliyor, ${lasted(at(r.expires) - Date.now())} kaldı`, { className: "pill wait" }) : node("span", names[r.state], { className: r.state === "approved" ? "pill ok" : "pill no" })],
    ["", r => {
      if (r.state !== "waiting") return r.decided ? `${r.decidedBy}, ${time(r.decided)}${r.state === "approved" ? `, ${hours(r.minutes)}${r.used ? "" : " (henüz bağlanmadı)"}` : ""}` : "";
      const d = node("span", ""), length = node("select", ""); length.setAttribute("aria-label", "Süre"); length.append(...limits.map(m => node("option", hours(m), { value: m, selected: m === 480 })));
      d.append(length, node("button", "Onayla", { className: "yes", onclick: () => answer(r, { approve: true, minutes: +length.value }) }), node("button", "Reddet", { className: "danger", onclick: () => answer(r, { approve: false }) })); return d;
    }]], "", ".pending");
}

const loaders = {
  async home(s) {
    const from = isoDay(new Date(Date.now() - (span - 1) * 864e5)), to = isoDay(new Date());
    const [r, last, status] = await Promise.all([api(`report?from=${from}&to=${to}`), api("sessions"), s.role === "hotspot" ? null : api("status")]);
    for (const b of document.querySelectorAll("[data-days]")) b.setAttribute("aria-pressed", +b.dataset.days === span);
    const tile = (kind, name, value, to) => { const b = node("button", "", { type: "button", className: kind, onclick: () => go(to) }); b.append(node("strong", String(value)), node("span", name)); return b; };
    $("#counts").replaceChildren(tile("live", "Şu an bağlı", s.counts.online, "sessions"), tile("wait", "Onay bekleyen", s.counts.pending, "sessions"), tile("today", "Bugünkü giriş", s.counts.today, "sessions"), ...(status ? [tile("past", "Reddedilen, son 24 saat", s.counts.rejected, "status")] : []));
    figures($("#usagefigures"), [["Misafir", r.total.people], ["Oturum", r.total.sessions], ["Veri", size(r.total.bytes)], ["Ortalama süre", lasted(r.total.minutes * 60000)]]);
    chart($("#c-days"), dayPoints(r.days, from, to));
    table("home", last.slice(0, 6), [["Kişi", person], ["Yöntem", x => x.method], ["Başladı", x => time(x.start)], ["Durum", ended], ["Veri", x => size(x.bytes)]], "Henüz giriş yok. İlk misafir bağlanınca burada görünür.");
    // Only what keeps guests from getting in is an alarm; the rest is on the to-do list.
    const broken = (status?.checks ?? []).filter(x => !x.ok && ["Portal", "Giriş", "FortiGate"].some(w => x.name.startsWith(w))), todo = (status?.setup ?? []).filter(x => !x.ok), health = $("#health");
    health.hidden = !status; health.classList.toggle("good", !broken.length); health.classList.toggle("alarm", broken.length > 0); health.textContent = broken.length ? broken.map(x => `${x.name}: ${x.text}`).join(" ") : "Sistem çalışıyor, misafirler giriş yapabilir.";
    $("#setup").hidden = !todo.length; $("#home .wide").classList.toggle("full", !todo.length);
    $("#setup ul").replaceChildren(...todo.map(c => {
      const li = node("li", ""), open = s.role === "super" || ["status", "sessions"].includes(c.tab); li.append(open ? node("button", c.name, { type: "button", onclick: () => go(c.tab) }) : node("strong", c.name), node("small", c.text)); return li; }));
  },
  async sessions(s) {
    $("#sessionhint").textContent = canDrop ? "Bağlantısı kesilen misafir yeniden giriş yapabilir. Girmesin istiyorsanız kara listeye alın." : "Bağlantı kesme henüz kurulmadı; FortiGate'te RADIUS ile giriş veya sınırlı bir API hesabı gerekiyor.";
    const q = [...new FormData($("#filter"))].filter(([, v]) => v), list = state => api("sessions?" + new URLSearchParams([...q, ["state", state]]));
    const [online, offline] = await Promise.all([list("online"), list("offline"), approvals()]), now = Date.now(), past = everyone || q.length ? offline : offline.slice(0, 20); shown = [...online, ...past];
    for (const u of picked) if (!shown.some(r => r.username === u)) picked.delete(u); bulk();
    $(".band.live b").textContent = online.length; $(".band.past b").textContent = offline.length === 200 ? "200+" : offline.length; $("#allpast").hidden = past.length === offline.length; $("#dropall").hidden = !canDrop || online.length < 2 || q.length > 0;
    const canPick = canDrop || s.role !== "hotspot", tick = r => { const b = node("input", "", { type: "checkbox", checked: picked.has(r.username), onchange: e => { e.target.checked ? picked.add(r.username) : picked.delete(r.username); bulk(); } }); b.setAttribute("aria-label", "Seç: " + (r.person ?? r.phone ?? r.username)); return b; };
    const first = [...(canPick ? [["", tick]] : []), ["Kişi", person], ["Yöntem", r => two(r.method, r.site)], ["Cihaz", r => two(r.ip, r.mac)], ["Başladı", r => { const [d, t] = time(r.start).split(" "); return two(d, t); }]], data = ["Veri", r => size(r.bytes)];
    table("sessions", online, [...first, ["Süre", r => two(lasted(now - at(r.start)), r.seconds && `${lasted(at(r.start) + r.seconds * 1000 - now)} kaldı`)], data,
      ...(canDrop ? [["", r => r.closable ? node("button", "Bağlantıyı kes", { className: "danger", onclick: e => dropSessions(e.target, `${r.person || r.username} bağlantısı kesilsin mi?`, { usernames: [r.username] }) }) : ""]] : [])], q.length ? "Bu aramaya uyan bağlı misafir yok." : "Şu an bağlı misafir yok.", ".online");
    table("sessions", past, [...first, ["Bitti", ended], ["Süre", r => r.stop ? lasted(at(r.stop) - at(r.start)) : ""], data], q.length ? "Bu aramaya uyan kayıt yok." : "Henüz biten bağlantı yok.", ".offline");
  },
  async users() {
    const act = (label, run) => node("button", label, { onclick: () => run().then(refresh).catch(x => { $("#users .error").textContent = x.message; }) });
    table("users", await api("users"), [["Ad soyad", r => r.fullName], ["Kullanıcı adı", r => r.username], ["Geçerlilik", r => r.validUntil ? time(new Date(new Date(r.validUntil) - 60000)) : "Süresiz"],
      ["Durum", r => !r.enabled ? "Kapalı" : r.validUntil && new Date(r.validUntil) < new Date() ? "Süresi doldu" : node("span", "Açık", { className: "on" })],
      ["", r => { const d = node("span", ""); d.append(
        act(r.enabled ? "Kapat" : "Aç", () => api("users/" + r.username, "PUT", { enabled: !r.enabled })),
        act("Yeni parola", async () => { if (confirm(`${r.username} için yeni parola üretilsin mi? Eskisi çalışmaz.`)) credential(await api(`users/${r.username}/password`, "POST")); }),
        act("Sil", async () => { if (confirm(`${r.username} silinsin mi? Bağlantı kayıtları kalır.`)) await api("users/" + r.username, "DELETE"); })); return d; }]], "Henüz kullanıcı yok. Yukarıdan ilk kullanıcıyı açın.");
  },
  async vouchers() {
    const states = { new: "Kullanılmadı", active: "Kullanımda", used: "Giriş hakkı bitti", expired: "Süresi doldu", cancelled: "İptal" };
    table("vouchers", await api("vouchers"), [["Kod", r => `${r.code.slice(0, 4)}-${r.code.slice(4)}`], ["Açıklama", r => r.label], ["Şube", r => r.site ?? "Hepsi"], ["Süre", r => hours(r.minutes)], ["Giriş", r => `${r.logins} / ${r.maxLogins}`],
      ["İlk kullanım", r => time(r.firstUsed)], ["Durum", r => states[r.state]],
      ["", r => ["new", "active"].includes(r.state) ? node("button", "İptal et", { onclick: async () => { if (confirm("Bilet iptal edilsin mi?")) { await api("vouchers/" + r.code, "DELETE"); refresh(); } } }) : ""]], "Henüz bilet yok.");
  },
  async codes() {
    table("codes", await api("codes"), [["Telefon", r => phone(r.phone)], ["MAC", r => r.mac], ["İstendi", r => time(r.created)], ["SMS", r => ({ sent: "Gönderildi", failed: "Gönderilemedi" })[r.sms] ?? "Bekliyor"],
      ["Deneme", r => String(r.attempts)], ["Doğrulandı", r => time(r.verified) || "Hayır"]], "Henüz kod istenmedi.");
  },
  async staff() {
    const act = (label, run) => node("button", label, { onclick: () => run().then(refresh).catch(x => { $("#staff .error").textContent = x.message; }) });
    table("staff", await api("staff"), [["Ad soyad", r => r.fullName], ["Kullanıcı adı", r => r.username], ["Rol", r => roles[r.role]], ["Şubeler", r => r.sites.join(", ") || "Hepsi"], ["Eklendi", r => time(r.created)],
      ["", r => { const d = node("span", ""); d.append(
        act("Yeni parola", async () => { if (confirm(`${r.username} için yeni parola üretilsin mi? Eskisi çalışmaz.`)) credential(await api(`staff/${r.username}/password`, "POST"), "#staffcreated"); }),
        act("Sil", async () => { if (confirm(`${r.username} silinsin mi?`)) await api("staff/" + r.username, "DELETE"); })); return d; }]], "Henüz panel kullanıcısı yok; yalnızca ana yönetici girebiliyor.");
  },
  async blocked(s) {
    $("#machint").hidden = s.disconnect;
    table("blocked", await api("blocked"), [["Tür", r => r.mac ? "Cihaz" : "Telefon"], ["Kim", r => r.mac ?? phone(r.phone)], ["Neden", r => r.reason], ["Eklendi", r => time(r.created)],
      ["", r => node("button", "Listeden çıkar", { onclick: async () => { await api("blocked/" + encodeURIComponent(r.mac ?? r.phone), "DELETE"); refresh(); } })]], "Kara liste boş.");
  },
  async allowed() {
    table("allowed", await api("allowed"), [["Telefon", r => phone(r.phone)], ["Kime ait", r => r.note], ["Eklendi", r => time(r.created)],
      ["", r => node("button", "Listeden çıkar", { onclick: async () => { await api("allowed/" + r.phone, "DELETE"); refresh(); } })]], "Beyaz liste boş.");
  },
  async audit() {
    table("audit", await api("audit?" + new URLSearchParams([...new FormData($("#auditfilter"))].filter(([, v]) => v))), eventColumns, "Bu aramaya uyan olay yok.");
  },
  async texts() {
    const t = await api("texts"), f = $("#textform").elements; for (const k of ["sms", "tr", "en"]) f[k].value = t[k];
    $("#defaultsms").textContent = t.defaultSms; $("#textversion").textContent = t.version; smsPreview();
  },
  poster() {},
  async account(s) { $("#me").textContent = `${s.name} (${roles[s.role]})`; $("#ownpassword").hidden = s.name === "admin"; $("#rootnote").hidden = s.name !== "admin"; },
  async sms() {
    const s = await api("sms"), f = $("#smsform");
    for (const k of ["provider", "user", "sender"]) f.elements[k].value = s[k];
    f.elements.password.value = ""; smsLabels();
  },
  async logs() {
    $("#verified").textContent = ""; days = (await api("logs")).map(d => ({ ...d, day: d.day.slice(0, 10) })); table("logs", days, [["Gün", r => node("a", r.day.slice(0, 10), { href: "/admin/api/logs/" + r.day.slice(0, 10) })], ["Kayıt", r => String(r.rows)], ["SHA-256", r => r.sha256], ["İmza", r => { const d = node("span", ""); d.append(node("button", "Denetle", { onclick: () => verify(r.day, d).catch(x => { $("#logs .error").textContent = x.message; }) })); return d; }]], "Henüz kapatılmış gün yok. İlk dosya, ilk oturumun ertesi günü oluşur.");
  },
  async traffic() {
    const f = $("#find").elements; if (!f.day.value) f.day.value = new Date().toLocaleDateString("sv-SE", { timeZone: "Europe/Istanbul" });
    const link = (day, part, text) => node("a", text, { href: `/admin/api/traffic/${day.slice(0, 10)}/${part}` });
    table("traffic", await api("traffic/days"), [["Gün", r => r.day.slice(0, 10)], ["Satır", r => String(r.rows)], ["Dosya", r => link(r.day, "dosya", "İndir")], ["Mühür", r => link(r.day, "muhur", "İndir")],
      ["Zaman damgası", r => r.stamped ? link(r.day, "damga", "İndir") : "Yok"], ["SHA-256", r => r.sha256]], "Henüz kapatılmış gün yok.", ".sealed");
  },
  async reports() {
    const f = $("#range").elements; if (!f.to.value) quick();
    const q = "?" + new URLSearchParams(["from", "to", "site", "method"].map(k => [k, f[k].value]).filter(([, v]) => v)), r = await api("report" + q), type = f.type.value, box = $("#reportbody");
    $("#csv").href = "/admin/api/report.csv" + q; box.replaceChildren();
    const count = [["Oturum", x => String(x.sessions)], ["Cihaz", x => String(x.devices)], ["Veri", x => size(x.bytes)], ["Ortalama süre", x => lasted(x.minutes * 60000)]], seen = [["Oturum", x => String(x.sessions)], ["Veri", x => size(x.bytes)], ["Ortalama süre", x => lasted(x.minutes * 60000)], ["Son bağlantı", x => time(x.last)]];
    const kinds = {
      days: ["Günlük oturum", [["Gün", x => trDay(x.label)], ...count]], hours: ["Saatlere göre yoğunluk", [["Saat", x => `${x.label}:00`], ...count]], sites: ["Şubeler", [["Şube", x => x.label], ...count]], methods: ["Giriş yöntemleri", [["Yöntem", x => x.label], ...count]],
      people: ["En çok bağlanan misafirler", [["Misafir", x => /^905\d{9}$/.test(x.label) ? phone(x.label) : x.label], ["Ad soyad", x => x.name], ...seen]], devices: ["En çok bağlanan cihazlar", [["Cihaz (MAC)", x => x.label], ...seen]],
      sms: ["SMS kullanımı", [["Gün", x => trDay(x.label)], ["İstenen kod", x => String(x.asked)], ["Gönderilen", x => String(x.sent)], ["Gönderilemeyen", x => String(x.failed)], ["Doğrulanan", x => String(x.verified)]]],
    };
    const total = node("dl", ""); figures(total, [["Misafir", r.total.people], ["Oturum", r.total.sessions], ["Cihaz", r.total.devices], ["Veri", size(r.total.bytes)], ["Ortalama süre", lasted(r.total.minutes * 60000)]]); if (type !== "sms") box.append(total);
    for (const k of type === "summary" ? ["sites", "methods", "days", "hours"] : [type]) {
      const [title, columns] = kinds[k], place = node("div", "", { className: "table" }); box.append(node("h2", title));
      if (r[k]?.length && ["days", "hours"].includes(k)) { const c = node("div", "", { className: "chart" }); box.append(c); chart(c, k === "days" ? dayPoints(r.days, f.from.value, f.to.value) : hourPoints(r.hours)); }
      box.append(place); fill(place, r[k] ?? [], columns, k === "sms" && !r.sms ? "SMS raporu şubeye veya yönteme göre ayrılamaz. Süzgeci kaldırın." : "Bu aralıkta kayıt yok.");
    }
  },
  // After a picture was uploaded the rest of the form stays as it is: it may hold changes that are not saved yet.
  async brand(_, keep) {
    const b = await api("brand" + look()), f = $("#look").elements;
    if (!keep) { f.name.value = b.name; f.color.value = b.color || "#0b6b5d"; f.welcome.value = b.welcome; f.theme.value = b.theme; f.logoSize.value = b.logoSize; $("#unsaved").hidden = true; }
    $("#nologo").hidden = !b.logo; $("#noback").hidden = !b.background; $("#resetlook").hidden = !b.own; preview();
  },
  async policy() {
    $("#entry").elements.scheme.value = (await api("entry")).scheme;
    const p = await api("policy" + branch()), f = $("#rules").elements;
    for (const k of ["minutes", "redirect", "downMbps", "upMbps", "quotaMb"]) f[k].value = p[k]; f.wait.value = p.wait; f.word.value = p.word; f.first.value = p.methods[0]; for (const k of ["askName", "askReference", "approval"]) f[k].checked = p[k];
    for (const x of f.methods) x.checked = p.methods.includes(x.value);
    $("#resetpolicy").hidden = !p.own;
    // What a folded part holds is written beside its name.
    const note = (id, text) => { $(`#${id} small`).textContent = text; };
    note("f-ask", [p.askName && "ad soyad", p.askReference && "kimi ziyaret", p.word && "gizli kelime"].filter(Boolean).join(", ") || "yalnızca telefon"); note("f-approval", p.approval ? "açık" : "kapalı");
    note("f-speed", [p.downMbps && `indirme ${p.downMbps} Mbps`, p.upMbps && `yükleme ${p.upMbps} Mbps`, p.quotaMb && `günde ${p.quotaMb} MB`].filter(Boolean).join(", ") || "sınırsız"); note("f-entry", $("#entry").elements.scheme.value.toUpperCase());
  },
  async status() {
    const s = await api("status"), makes = { fortigate: "FortiGate", mikrotik: "MikroTik", pfsense: "pfSense", watchguard: "WatchGuard" };
    const mark = (ok, yes, no) => node("span", ok ? yes : no, { className: ok ? "on" : "bad" });
    table("status", s.checks, [["Kontrol", r => r.name], ["Sonuç", r => mark(r.ok, "Tamam", "Eksik")], ["Açıklama", r => r.text]], "", ".checks");
    table("status", s.gateways, [["Ad", r => r.name], ["Marka", r => makes[r.kind]], ["Giriş adresi", r => r.address], ["Son sayfa", r => time(r.visit) || "Yok"], ["Son oturum", r => time(r.login) || "Yok"], ["Son bildirim", r => time(r.notice) || "Yok"]], "", ".gateways");
    table("status", s.steps, [["Zaman", r => clock(r.at)], ["Cihaz (MAC)", r => r.mac], ["Ağ geçidi", r => r.site], ["Adım", r => r.ok ? r.text : node("span", r.text, { className: "bad" })]], "Son 24 saatte hiçbir telefon portala gelmedi.", ".steps");
  },
};
const roles = { super: "Süper yönetici", ofis: "Yönetici", hotspot: "Hotspot yetkilisi" };
let days = [];
async function verify(day, place) { const v = await api(`logs/${day}/verify`); place.replaceChildren(node("span", v.ok ? "Sağlam" : "Bozuk", { className: v.ok ? "pill ok" : "pill no", title: v.text })); return v; }
$("#verifyall").onclick = async e => {
  const say = text => { $("#verified").textContent = text; }, list = days.slice(0, 31); if (!list.length) return say("Denetlenecek gün yok."); e.target.disabled = true;
  try { const wrong = []; for (const [i, d] of list.entries()) { say(`${i + 1} / ${list.length}`); const v = await api(`logs/${d.day}/verify`); if (!v.ok) wrong.push(`${trDay(d.day)}: ${v.text}`); } say(wrong.length ? wrong.join(" ") : `${list.length} günün hepsi sağlam.`); } catch (x) { say(x.message); } finally { e.target.disabled = false; }
};
function smsPreview() { const f = $("#textform").elements; $("#smspreview").textContent = (f.sms.value || $("#defaultsms").textContent).replaceAll("#KOD#", "482913"); }
$("#textform").elements.sms.oninput = smsPreview;
$("#textform").onsubmit = async e => {
  e.preventDefault(); const error = $("#texts .error"), ok = $("#texts .notice"); error.textContent = ""; ok.hidden = true;
  try { await api("texts", "PUT", Object.fromEntries(new FormData(e.target))); await refresh(); ok.textContent = "Kaydedildi."; ok.hidden = false; } catch (x) { error.textContent = x.message; }
};
$("#ownpassword").onsubmit = async e => {
  e.preventDefault(); const error = $("#account .error"), form = e.target; error.textContent = "";
  try { await api("account/password", "POST", Object.fromEntries(new FormData(form))); form.reset(); alert("Parola değişti. Yeni parolanızla yeniden giriş yapın."); show(false); } catch (x) { error.textContent = x.message; }
};
$("#auditfilter").onsubmit = e => { e.preventDefault(); refresh().catch(() => {}); };
$("#allow").onsubmit = async e => {
  e.preventDefault(); const error = $("#allowed .error"), form = e.target; error.textContent = "";
  try { await api("allowed", "POST", Object.fromEntries(new FormData(form))); form.reset(); await refresh(); } catch (x) { error.textContent = x.message; }
};
$("#block").elements.kind.onchange = e => { $("#blocklabel").textContent = e.target.value === "mac" ? "Cihazın MAC adresi" : "Telefon (birden çoksa virgülle ayırın)"; };
$("#addstaff").elements.role.onchange = e => { $("#staffsites").hidden = e.target.value !== "hotspot"; };
// Ready-made ranges of the reports
function quick() {
  const f = $("#range").elements, q = f.quick.value, today = isoDay(new Date()), ago = n => isoDay(new Date(Date.now() - n * 864e5)), first = today.slice(0, 8) + "01", before = isoDay(new Date(Date.parse(first) - 864e5));
  const [from, to] = { today: [today, today], yesterday: [ago(1), ago(1)], month: [first, today], last: [before.slice(0, 8) + "01", before] }[q] ?? [ago(+(q || 30) - 1), today]; f.from.value = from; f.to.value = to;
}
$("#range").onchange = e => { if (e.target.name === "quick" && e.target.value) quick(); if (["from", "to"].includes(e.target.name)) $("#range").elements.quick.value = ""; else $("#range").requestSubmit(); };
$("#printreport").onclick = () => {
  const f = $("#range").elements, box = $("#print"), extra = [f.site.value, f.method.value].filter(Boolean).join(", "); box.className = "report";
  box.replaceChildren(node("h1", `${$("#site").textContent}: ${f.type.selectedOptions[0].textContent}`), node("p", `${trDay(f.from.value)} - ${trDay(f.to.value)}${extra ? ", " + extra : ""}. Hazırlandı: ${time(new Date())}`), ...[...$("#reportbody").children].map(x => x.cloneNode(true))); print();
};
function credential(c, box = "#created") { const p = $(box); p.hidden = false; p.textContent = `Kullanıcı adı: ${c.username}  Parola: ${c.password}  (Parola bir daha gösterilmez, şimdi not alın.)`; }
const smsInfo = {
  "": ["", "", "Kodlar yalnızca sunucu loguna yazılır. İnternetten gelen misafirlere bu modda SMS seçeneği gösterilmez."],
  netgsm: ["Abone numarası", "Parola (veya v3 API anahtarı)", "FortiLogger gibi programlarda kullandığınız abone numarası ve parolayı yazın. Netgsm'in yeni API (v3) anahtarını yazarsanız o kullanılır. İzinli IP listesinde bu sunucunun dış IP adresi bulunmalı. Başlığı Netgsm'de kayıtlı olduğu gibi yazın. OTP SMS paketi yoksa kod normal SMS olarak gönderilir."],
  iletimerkezi: ["API anahtarı (key)", "API hash", "İleti Merkezi panelinde Ayarlar > Güvenlik > Erişim İzinleri altında API erişimi açık olmalı."],
  verimor: ["Kullanıcı adı (908501234567 gibi)", "API şifresi", "Verimor SMS ayarlarında bu sunucunun dış IP adresine izin verilmeli."],
  telefon: ["Kullanıcı adı", "Parola", "Android telefona \"SMS Gateway for Android\" uygulamasını kurun. Telefon ofis ağındaysa Local Server'ı açıp uygulamadaki adresi yazın. Dışarıdaysa Cloud Server'ı açın ve adresi boş bırakın; o zaman numaralar ve kodlar uygulamanın yurt dışındaki sunucusundan geçer, yalnızca deneme için kullanın. Kullanıcı adı ve parola uygulamanın ana ekranında yazar. SMS telefondaki SIM'in paketinden gider.", "Telefonun adresi (Cloud Server için boş)"],
};
function smsLabels() {
  const [user, pass, hint, sender = "Onaylı SMS başlığı"] = smsInfo[$("#smsform").elements.provider.value];
  $("#smsuser").textContent = user; $("#smspass").textContent = pass; $("#smssender").textContent = sender; $("#smshint").textContent = hint;
  for (const x of document.querySelectorAll("#sms [data-live]")) x.hidden = !user;
  $("#smscheck").hidden = $("#smsform").elements.provider.value !== "netgsm";
}
// Branch lists; a choice made before stays. Staff cannot choose "all branches".
const names = { home: "Gösterge paneli", sessions: "Bağlantılar", allowed: "Beyaz liste", blocked: "Kara liste", users: "Misafir hesapları", vouchers: "Biletler", poster: "WiFi afişi", reports: "Raporlar", codes: "SMS kodları", logs: "Günlük dosyalar", traffic: "Trafik kaydı", audit: "Olay günlüğü",
  policy: "Hotspot ayarları", brand: "Giriş ekranı", texts: "Metinler", sms: "SMS ayarları", status: "Sistem durumu", staff: "Panel kullanıcıları", account: "Profilim" };
// The menu names areas; the pages of the open area are tabs above it. Who may see one page only gets that page's name in the menu.
function menu(may) {
  for (const b of document.querySelectorAll("nav button")) {
    const pages = b.dataset.pages.split(" ").filter(may), here = pages.includes(tab), label = $("span", b); b.area ??= label.textContent;
    b.hidden = !pages.length; b.toggleAttribute("aria-current", here); if (!pages.length) continue;
    b.dataset.tab = pages[0]; label.textContent = pages.length > 1 ? b.area : names[pages[0]];
    if (!here) continue;
    $("#title").textContent = label.textContent; $("#pages").hidden = pages.length < 2;
    $("#pages").replaceChildren(...pages.map(p => { const t = node("button", names[p], { type: "button", onclick: () => go(p) }); t.setAttribute("aria-pressed", p === tab); return t; }));
  }
}
function fillSites(s) {
  for (const x of document.querySelectorAll("[data-sites]")) {
    const all = x.dataset.sites && (s.role !== "hotspot" || "any" in x.dataset) ? [node("option", x.dataset.sites, { value: "" })] : [], names = s.sites.join("\n") + s.staff;
    if (x.names !== names) { x.replaceChildren(...all, ...s.sites.map(n => node("option", n, { value: n }))); x.names = names; }
  }
}
async function refresh() {
  const s = await api("summary"), allowed = ["home", "sessions", "vouchers", "reports", "account", ...(s.role === "ofis" ? ["users", "poster", "codes", "allowed", "blocked", "logs", "traffic", "status"] : [])]; role = s.role;
  if (s.staff && !allowed.includes(tab)) tab = "home";
  fillSites(s);
  canDrop = s.disconnect;
  if (!$("#langpick").options.length) $("#langpick").replaceChildren(...s.languages.map(([value, name]) => node("option", name, { value })));
  asking = s.counts.pending; $("#langnames").textContent = s.languages.map(l => l[1]).join(", "); $("#pending").textContent = s.counts.pending; $("#pending").hidden = !s.counts.pending; document.title = (s.counts.pending ? `(${s.counts.pending}) ` : "") + "Hotspot yönetimi";
  $("#testmode").hidden = s.staff || !s.smsTestMode || !["home", "codes", "sms"].includes(tab);
  menu(p => !s.staff || allowed.includes(p));
  for (const x of document.querySelectorAll("main > section")) x.hidden = x.id !== tab;
  show(true);
  await loaders[tab](s);
}
function drawer(open) { $("#side").classList.toggle("open", open); $("#shade").hidden = !open; $("#menu").setAttribute("aria-expanded", open); }
function go(to) { $("#created").hidden = $("#staffcreated").hidden = $("#sms .notice").hidden = $("#brand .notice").hidden = $("#policy .notice").hidden = $("#texts .notice").hidden = $("#sessions .notice").hidden = true; if (to !== tab) { picked.clear(); bulk(); everyone = false; } tab = to; drawer(false); scrollTo(0, 0); refresh().catch(() => {}); }
$("nav").onclick = e => { const b = e.target.closest("[data-tab]"); if (b) go(b.dataset.tab); };
for (const b of document.querySelectorAll("[data-go]")) b.onclick = () => go(b.dataset.go);
$("#menu").onclick = () => drawer(!$("#side").classList.contains("open")); $("#shade").onclick = () => drawer(false);
$("#peek").onclick = () => { const p = $("#password"), on = p.type === "password"; p.type = on ? "text" : "password"; $("#peek").setAttribute("aria-pressed", on); };
$("#filter").onsubmit = e => { e.preventDefault(); refresh(); };
$("#logout").onclick = async () => { await api("logout", "POST"); show(false); };
$("#login").onsubmit = async e => {
  e.preventDefault(); const error = $("#login .error"); error.textContent = "";
  try { await api("login", "POST", { username: $("#username").value, password: $("#password").value }); $("#password").value = ""; $("#password").type = "password"; $("#peek").setAttribute("aria-pressed", false); await refresh(); } catch (x) { error.textContent = x.message; }
};
$("#addvouchers").onsubmit = async e => {
  e.preventDefault(); const error = $("#vouchers .error"), f = new FormData(e.target); error.textContent = "";
  try { lastCodes = (await api("vouchers", "POST", { label: f.get("label"), count: +f.get("count"), minutes: +f.get("minutes"), maxLogins: +f.get("maxLogins"), site: f.get("site") })).codes; await refresh(); } catch (x) { error.textContent = x.message; }
};
function qr({ size, path }, label) {
  const ns = "http://www.w3.org/2000/svg", s = document.createElementNS(ns, "svg"), p = document.createElementNS(ns, "path");
  s.setAttribute("viewBox", `0 0 ${size} ${size}`); s.setAttribute("role", "img"); s.setAttribute("aria-label", label); s.setAttribute("shape-rendering", "crispEdges"); p.setAttribute("d", path); s.append(p);
  return s;
}
$("#posterform").onsubmit = async e => {
  e.preventDefault(); const error = $("#poster .error"), f = new FormData(e.target), ssid = f.get("ssid").trim(), password = f.get("password"); error.textContent = "";
  try {
    const d = await api("poster?" + new URLSearchParams({ ssid, password }));
    const step = (n, code, label, tr, en, ...rows) => { const x = node("div", "", { className: "step" }), t = node("div", ""); t.append(node("h3", `${n}. ${tr}`), node("p", en, { className: "en" }), ...rows); x.append(qr(code, label), t); return x; };
    const row = (k, v) => { const p = node("p", `${k}: `); p.append(node("strong", v)); return p; };
    $("#sheet").replaceChildren(node("p", $("#site").textContent, { className: "name" }), node("h2", "Misafir WiFi / Guest WiFi"),
      step(1, d.wifi, "WiFi bağlantı kodu", "WiFi'a bağlanın", "Join the WiFi", row("Ağ / Network", ssid), ...(password ? [row("Parola / Password", password)] : [])),
      step(2, d.portal, "Giriş sayfası kodu", "Giriş yapın", "Log in", node("p", "Giriş sayfası açılmazsa tarayıcıya yazın: / If no login page opens, type:"), node("p", d.address, { className: "address" }), node("p", "Sonra \"İnternete bağlan\"a basın. / Then press \"Go online\".")),
      node("p", "Bilgisayarda Chrome, WiFi'a bağlanırken \"güvenli bağlantı\" uyarısı gösterirse: pencereyi kapatıp yukarıdaki adresi yazın ya da \"Siteye devam et\"e basın. / If Chrome shows a connection warning while joining, type the address above or choose \"Continue to site\".", { className: "warn" }));
    $("#sheet").hidden = false; $("#printposter").disabled = false;
  } catch (x) { error.textContent = x.message; }
};
$("#posterform").oninput = () => { $("#printposter").disabled = true; };
$("#printposter").onclick = () => { $("#print").className = "sheet"; $("#print").replaceChildren(...[...$("#sheet").childNodes].map(x => x.cloneNode(true))); print(); };
$("#printvouchers").onsubmit = async e => {
  e.preventDefault(); const error = $("#vouchers .error"), f = new FormData(e.target); error.textContent = "";
  try {
    const all = await api("vouchers"), chosen = all.filter(v => v.state === "new" && (f.get("which") === "new" || lastCodes.includes(v.code)));
    if (!chosen.length) { error.textContent = f.get("which") === "last" ? "Bu sayfa açıldığından beri bilet üretilmedi. Önce bilet üretin veya \"Kullanılmamış hepsi\"ni seçin." : "Kullanılmamış bilet yok."; return; }
    $("#print").className = ""; $("#print").replaceChildren(...chosen.map(v => {
      const c = node("div", ""), ssid = f.get("ssid").trim();
      c.append(node("strong", $("#site").textContent), node("p", ssid ? `WiFi: ${ssid}` : "Misafir WiFi ağına bağlanın"), node("p", `${v.code.slice(0, 4)}-${v.code.slice(4)}`, { className: "code" }),
        node("p", `${hours(v.minutes)}, ilk girişten itibaren. ${v.maxLogins} giriş hakkı.`), node("p", "Açılan sayfada \"Bilet kodu ile gir\"i seçin. / Choose \"Use a voucher\"."));
      return c;
    }));
    print();
  } catch (x) { error.textContent = x.message; }
};
$("#find").onsubmit = async e => {
  e.preventDefault(); const error = $("#traffic .error"), box = $("#traffic .found"); error.textContent = ""; box.textContent = "Aranıyor…";
  try {
    const r = await api("traffic?" + new URLSearchParams(new FormData(e.target)));
    table("traffic", r.rows, [["Bitiş", x => clock(x[0])], ["Cihaz", x => x[1]], ["Kullanıcı", x => x[2]], ["MAC", x => x[3]], ["İç adres", x => `${x[4]}:${x[5]}`], ["Hedef", x => `${x[6]}:${x[7]}`], ["Gerçek IP", x => x[8] ? `${x[8]}:${x[9]}` : ""], ["Süre", x => `${x[11] || 0} sn`]], "Bu günde bu aramaya uyan kayıt yok.", ".found");
    if (r.more) error.textContent = "Yalnızca ilk 500 satır gösteriliyor. Aramayı daraltın veya dosyayı indirin.";
  } catch (x) { box.textContent = ""; error.textContent = x.message; }
};
$("#range").onsubmit = async e => { e.preventDefault(); const error = $("#reports .error"); error.textContent = ""; try { await refresh(); } catch (x) { error.textContent = x.message; } };
const look = () => "?" + new URLSearchParams({ site: $("#branchlook").elements.site.value });
$("#branchlook").onchange = () => { $("#brand .notice").hidden = true; refresh(); };
$("#resetlook").onclick = () => brandDo(() => api("brand" + look(), "DELETE"), "Şube genel görünümü kullanıyor.");
$("#addstaff").onsubmit = async e => {
  e.preventDefault(); const error = $("#staff .error"), form = e.target, f = new FormData(form); error.textContent = "";
  try { credential(await api("staff", "POST", { fullName: f.get("fullName"), username: f.get("username"), role: f.get("role"), sites: f.getAll("sites") }), "#staffcreated"); form.reset(); $("#staffsites").hidden = false; await refresh(); } catch (x) { error.textContent = x.message; }
};
async function brandDo(run, message, keep) {
  const error = $("#brand .error"), ok = $("#brand .notice"); error.textContent = ""; ok.hidden = true;
  try { await run(); ok.textContent = message; ok.hidden = false; await loaders.brand(null, keep); await emblem(); } catch (x) { error.textContent = x.message; }
}
const draft = () => ({ ...Object.fromEntries(new FormData($("#look"))), site: $("#branchlook").elements.site.value });
// The real guest page in a frame, with the values as they stand in the form.
function preview() { $("#backbox").hidden = $("#look").elements.theme.value !== "foto"; $("#preview").src = "/admin/api/preview?" + new URLSearchParams({ ...draft(), sayfa: $("#pagepick").value, dil: $("#langpick").value || "tr", t: Date.now() }); }
let waiting;
$("#pagepick").onchange = $("#langpick").onchange = () => preview();
$("#look").oninput = () => { $("#unsaved").hidden = false; $("#brand .notice").hidden = true; clearTimeout(waiting); waiting = setTimeout(preview, 300); };
$("#look").onsubmit = e => { e.preventDefault(); brandDo(() => api("brand", "PUT", draft()), "Kaydedildi. Misafirler yeni görünümü görür."); };
for (const b of document.querySelectorAll("[data-view]")) b.onclick = () => { $("#frame").className = b.dataset.view; for (const x of document.querySelectorAll("[data-view]")) x.setAttribute("aria-pressed", x === b); };
// Makes a picture small enough for a phone that has no internet yet. A logo stays PNG, because of its transparent ground.
async function shrink(file, side, limit, type) {
  if (file.size <= limit && ["image/png", "image/jpeg"].includes(file.type)) return file;
  let image; try { image = await createImageBitmap(file); } catch { throw new Error("Bu resim açılamadı. PNG, JPEG veya WebP seçin."); }
  for (let to = side; to >= 200; to *= 0.75) {
    const k = Math.min(1, to / Math.max(image.width, image.height)), c = Object.assign(document.createElement("canvas"), { width: Math.max(1, Math.round(image.width * k)), height: Math.max(1, Math.round(image.height * k)) });
    c.getContext("2d").drawImage(image, 0, 0, c.width, c.height);
    const small = await new Promise(done => c.toBlob(done, type, 0.82));
    if (small && small.size <= limit) return small;
  }
  throw new Error("Resim yeterince küçültülemedi. Daha küçük bir resim seçin.");
}
function upload(input, path, side, limit, type, message) {
  $(input).onchange = e => { const file = e.target.files[0]; e.target.value = ""; if (file) brandDo(async () => {
    const r = await fetch(`/admin/api/${path}${look()}`, { method: "PUT", body: await shrink(file, side, limit, type) });
    if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error ?? "Resim yüklenemedi.");
  }, message, true); };
}
upload("#logofile", "logo", 600, 200 * 1024, "image/png", "Logo yüklendi.");
upload("#backfile", "background", 1920, 600 * 1024, "image/jpeg", "Fotoğraf yüklendi.");
$("#nologo").onclick = () => brandDo(() => api("logo" + look(), "DELETE"), "Logo kaldırıldı.", true);
$("#noback").onclick = () => brandDo(() => api("background" + look(), "DELETE"), "Fotoğraf kaldırıldı.", true);
const presets = {
  kurumsal: ["modern", "#1f4e79", "Ofisimize hoş geldiniz."], otel: ["foto", "#12406b", "Hoş geldiniz, iyi tatiller dileriz."], kafe: ["renkli", "#7a3e1d", "Hoş geldiniz, afiyet olsun."],
  okul: ["renkli", "#1b5e3b", "Okulumuza hoş geldiniz."], saglik: ["modern", "#00707a", "Geçmiş olsun, sağlıklı günler dileriz."], magaza: ["koyu", "#d9480f", "Hoş geldiniz, keyifli alışverişler."],
};
for (const b of document.querySelectorAll("[data-preset]")) b.onclick = () => {
  const f = $("#look").elements; [f.theme.value, f.color.value, f.welcome.value] = presets[b.dataset.preset]; $("#look").oninput();
};
const branch = () => "?" + new URLSearchParams({ site: $("#branchpolicy").elements.site.value });
async function policyDo(run, message) {
  const error = $("#policy .error"), ok = $("#policy .notice"); error.textContent = ""; ok.hidden = true;
  try { await run(); await loaders.policy(); ok.textContent = message; ok.hidden = false; } catch (x) { error.textContent = x.message; }
}
$("#branchpolicy").onchange = () => { $("#policy .notice").hidden = true; refresh(); };
$("#resetpolicy").onclick = () => policyDo(() => api("policy" + branch(), "DELETE"), "Şube genel kuralları kullanıyor.");
$("#entry").onsubmit = e => {
  e.preventDefault(); const scheme = $("#entry").elements.scheme.value;
  if (scheme === "http" && !confirm("HTTP şifresizdir: misafirlerin parolaları ve kodları aynı WiFi'dakiler tarafından okunabilir. Devam edilsin mi?")) return;
  policyDo(() => api("entry", "PUT", { scheme }), scheme === "http" ? "Giriş sayfası artık HTTP." : "Giriş sayfası artık HTTPS.");
};
// A wrong value in a folded part would stop the form without a word.
$("#rules").addEventListener("invalid", e => { const fold = e.target.closest("details"); if (fold) fold.open = true; }, true);
$("#rules").onsubmit = e => {
  e.preventDefault(); const f = new FormData(e.target);
  policyDo(() => api("policy", "PUT", { site: $("#branchpolicy").elements.site.value, redirect: f.get("redirect"), ...Object.fromEntries(["minutes", "downMbps", "upMbps", "quotaMb", "wait"].map(k => [k, +f.get(k)])), word: f.get("word"), askName: f.has("askName"), askReference: f.has("askReference"), approval: f.has("approval"),
    methods: [f.get("first"), ...f.getAll("methods")].filter((m, i, l) => l.indexOf(m) === i && f.getAll("methods").includes(m)) }), "Kaydedildi. Yeni girişlerde geçerli.");
};
$("#adduser").onsubmit = async e => {
  e.preventDefault(); const error = $("#users .error"), form = e.target; error.textContent = "";
  const body = Object.fromEntries([...new FormData(form)].filter(([, v]) => v));
  try { credential(await api("users", "POST", body)); form.reset(); await refresh(); } catch (x) { error.textContent = x.message; }
};
$("#smsform").elements.provider.onchange = smsLabels;
async function smsDo(run, message) {
  const error = $("#sms .error"), ok = $("#sms .notice"); error.textContent = ""; ok.hidden = true;
  try { await run(); ok.textContent = message; ok.hidden = false; await refresh(); } catch (x) { error.textContent = x.message; }
}
$("#smscheck").onclick = async e => {
  const error = $("#sms .error"), ok = $("#sms .notice"); error.textContent = ""; ok.hidden = true; e.target.disabled = true;
  try {
    const { headers, sender } = await api("sms/check"), known = headers.includes(sender);
    const names = headers.join(", ") || "yok";
    if (known) { ok.textContent = `Hesap çalışıyor. Kayıtlı başlıklar: ${names}.`; ok.hidden = false; } else error.textContent = `Hesap çalışıyor ama "${sender}" başlığı kayıtlı değil. Kayıtlı başlıklar: ${names}.`;
  } catch (x) { error.textContent = x.message; } finally { e.target.disabled = false; }
};
$("#smsform").onsubmit = e => { e.preventDefault(); const f = e.target; smsDo(() => api("sms", "PUT", Object.fromEntries(new FormData(f))), "Kaydedildi."); };
$("#smstest").onsubmit = e => { e.preventDefault(); const f = e.target; smsDo(() => api("sms/test", "POST", Object.fromEntries(new FormData(f))), "Mesaj sağlayıcıya iletildi. Telefonu kontrol edin."); };
$("#block").onsubmit = async e => {
  e.preventDefault(); const error = $("#blocked .error"), form = e.target; error.textContent = "";
  try { const f = new FormData(form); await api("blocked", "POST", { [f.get("kind")]: f.get("value"), reason: f.get("reason") }); form.reset(); $("#block").elements.kind.onchange({ target: { value: "phone" } }); await refresh(); } catch (x) { error.textContent = x.message; }
};
// Not while sessions are ticked or a time is being chosen: the list would change under the hand.
const busy = () => picked.size || document.activeElement?.matches("td select, #sessions input, #sessions select");
setInterval(() => { if (!$("#panel").hidden && !busy() && (["home", "codes"].includes(tab) || (tab === "sessions" && !asking))) refresh().catch(() => {}); }, 30000);
setInterval(() => { if (!$("#panel").hidden && !busy() && (tab === "status" || (tab === "sessions" && asking))) refresh().catch(() => {}); }, 10000);
// Elsewhere only the number of guests who wait for an answer.
setInterval(async () => { if ($("#panel").hidden || ["home", "codes", "sessions", "status"].includes(tab)) return; try { const { counts } = await api("summary"); $("#pending").textContent = counts.pending; $("#pending").hidden = !counts.pending; document.title = (counts.pending ? `(${counts.pending}) ` : "") + "Hotspot yönetimi"; } catch {} }, 30000);
emblem().catch(() => {}); refresh().catch(() => { if ($("#panel").hidden) show(false); });
