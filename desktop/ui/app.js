"use strict";

const $ = id => document.getElementById(id);
const platform = window.__TAURI__;
const windowApi = platform?.window.getCurrentWindow();
const paths = {
  catalog: '<rect x="3" y="3" width="12" height="14" rx="1.4"/><path d="M7 6.5h5m-5 3h5m-5 3h3M17 6v11"/>',
  installed: '<path d="M3 8.5l7-4 7 4v7l-7 4-7-4zM3 8.5l7 4 7-4M10 12.5v7"/>',
  settings: '<circle cx="10" cy="10" r="3"/><path d="M10 2v2.5m0 11V18M2 10h2.5m11 0H18M4.4 4.4l1.8 1.8m7.6 7.6 1.8 1.8m0-11.2-1.8 1.8m-7.6 7.6-1.8 1.8"/>',
  screen: '<rect x="2.5" y="3.5" width="15" height="10.5" rx="1.5"/><path d="M10 14v3m-3 0h6"/>',
  drive: '<rect x="2.5" y="5" width="15" height="10" rx="2"/><path d="M5.5 11.5h5m3 0h1.5"/>',
  search: '<circle cx="8.5" cy="8.5" r="4.8"/><path d="M12.2 12.2l4 4"/>',
  download: '<path d="M10 3v9m-3.5-3.5L10 12l3.5-3.5M4.5 13v3h11v-3"/>'
};
for (const icon of document.querySelectorAll("[data-icon]")) {
  icon.innerHTML = '<svg viewBox="0 0 20 20" aria-hidden="true">' + paths[icon.dataset.icon] + '</svg>';
}

const service = (action, args = {}) => {
  if (!platform) return Promise.reject(new Error("Ouvre VicePort depuis son exécutable."));
  return platform.core.invoke("service", { action, args });
};
const pick = (directory, title, filters = [], defaultPath) =>
  platform.dialog.open({ directory, title, filters, defaultPath, multiple: false });

let model = { ports: [], benchmarks: [], version: "" };
let state;
let page = "catalog";
let gpu = "all";
let selected = "";
let detailKey;
let tableKey;
let settingsKey;
let loading = true;
let polling = false;
let updateShown;
let noticeShown;
let toastTimer;

const esc = value => String(value ?? "").replace(/[&<>"']/g, char => ({
  "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
}[char]));
const code = value => esc(value);
const fmt = (n, digits = 1) => new Intl.NumberFormat("fr-FR", { maximumFractionDigits: digits }).format(n);
const disk = n => n == null ? "—" : fmt(n / 1e9) + " Go";
const size = n => n >= 1073741824 ? fmt(n / 1073741824) + " Gio"
  : n >= 1048576 ? fmt(n / 1048576) + " Mio" : fmt(n / 1024, 0) + " Kio";
const stateOf = id => state?.ports?.[id];
const stages = ["Recherche", "Chargement", "Démarrage", "Périphérique graphique", "Menus", "Premières images",
  "Cinématiques", "Scène 3D", "Image reconnaissable", "En jeu", "Jouabilité rapportée"];
const milestone = port => port.tracker?.milestone ?? port.milestone ?? "Non connu";
const compactTime = value => value
  ? new Intl.DateTimeFormat("fr-FR", { dateStyle: "short", timeStyle: "short" }).format(new Date(value))
  : "";

function errorText(error) {
  return typeof error === "string" ? error : error?.message || "Une erreur est survenue.";
}

function toast(message, link = false) {
  clearTimeout(toastTimer);
  const target = $("toast");
  target.innerHTML = "<span>" + esc(message) + "</span>" +
    (link ? '<button class="button" data-act="open-settings">Réglages</button>' : "") +
    '<button class="button flat" data-act="close-toast" aria-label="Fermer le message">×</button>';
  target.hidden = false;
  if (!link) toastTimer = setTimeout(() => target.hidden = true, 5400);
}

function vendor(name) {
  if (/RTX|NVIDIA/i.test(name)) return "NVIDIA";
  if (/Radeon|RX |AMD/i.test(name)) return "AMD";
  if (/Arc|Intel/i.test(name)) return "Intel";
  return "";
}
function vendors(port) {
  return port.vendors ?? [...new Set(port.gpus.map(vendor).filter(Boolean))];
}
function portMeasures(id) {
  const rows = model.benchmarks.filter(row => row.port === id);
  const report = model.ports.find(row => row.id === id)?.tracker;
  if (report?.low != null && report.high != null) {
    const stable = report.low === report.high;
    rows.push({
      origin: "Suivi communautaire", reference: state?.feed?.source ?? "https://vuyp.github.io/gta6-pc-race/",
      gpu: report.speedVendor ?? "Fabricant non précisé", scene: "Séquence en jeu référencée par le suivi",
      date: report.updated.slice(0, 10), fps: stable ? report.low : null, low: stable ? null : report.low,
      fpsMax: stable ? null : report.high, inGame: true, isTracker: true
    });
  }
  return rows.sort((a, b) => b.date.localeCompare(a.date));
}
function representative(port, sort) {
  const active = stateOf(port.id)?.active?.version;
  const filter = page === "installed" ? "all" : gpu;
  const data = portMeasures(port.id).filter(b => (filter === "all" || filter === vendor(b.gpu))
    && (sort !== "pc" || b.onThisPc && (!active || active === b.version))
    && (sort === "quality" ? b.completeVisuals : b.inGame !== false && (b.fps != null || b.fpsMax != null || b.low != null)));
  return sort === "pc" ? (data.find(b => b.version === active) ?? data[0]) : data[0];
}
function performance(record) {
  if (!record) return -1;
  if (record.fps != null) return record.fps;
  if (record.fpsMax != null && record.low != null) return (record.fpsMax + record.low) / 2;
  return record.low ?? -1;
}
function fps(record, menu = false) {
  if (!record) return "Non connu";
  if (menu) return record.menu == null ? "Non connu" : fmt(record.menu) + " FPS";
  if (record.fps != null) return fmt(record.fps) + " FPS";
  if (record.fpsMax != null && record.low != null) return fmt(record.low) + "–" + fmt(record.fpsMax) + " FPS";
  return record.low == null ? "Non connu" : "Bas " + fmt(record.low) + " FPS";
}

function renderLibrary() {
  const installed = page === "installed";
  $("library").hidden = page === "settings";
  $("settings").hidden = page !== "settings";
  if (page === "settings") return renderSettings();
  $("page-title").textContent = installed ? "Installations" : "Catalogue";
  $("gpu-filters").hidden = installed;
  $("filters").hidden = installed;
  const sort = $("sort").value;
  const query = $("search").value.toLocaleLowerCase("fr").trim();
  const rows = model.ports.flatMap(port => {
    const local = stateOf(port.id);
    const makers = vendors(port);
    if (installed && !local?.installed?.length) return [];
    if (!installed && gpu !== "all" && !makers.includes(gpu)) return [];
    const text = [port.name, port.author, milestone(port), ...port.gpus, ...makers].join(" ").toLocaleLowerCase("fr");
    if (!text.includes(query)) return [];
    return [{ port, local, makers, measure: representative(port, sort) }];
  });
  if (!installed) rows.sort((a, b) => {
    const ma = a.measure, mb = b.measure;
    if (sort === "quality") return (ma?.visualDefects ?? Infinity) - (mb?.visualDefects ?? Infinity);
    if (sort === "stage") {
      const score = stages.indexOf(milestone(b.port)) - stages.indexOf(milestone(a.port));
      if (score) return score;
    }
    if (sort === "news") {
      const recent = (b.port.tracker?.updated ?? b.port.discoveredAt ?? "").localeCompare(a.port.tracker?.updated ?? a.port.discoveredAt ?? "");
      if (recent) return recent;
    }
    if (sort === "pc" && (ma?.low ?? -1) !== (mb?.low ?? -1)) return (mb?.low ?? -1) - (ma?.low ?? -1);
    return performance(mb) - performance(ma) || (mb?.low ?? -1) - (ma?.low ?? -1);
  });
  $("count").textContent = loading ? "Chargement du catalogue…" :
    installed ? rows.length + (rows.length === 1 ? " port détecté" : " ports détectés") :
    rows.length + (rows.length === 1 ? " projet" : " projets") +
    (sort === "speed" ? " · mesures en jeu, scènes et PC différents" :
      sort === "pc" ? " · RTX 5070 Ti, 7800X3D, 32 Go" :
      sort === "quality" ? " · eau, textures, éclairage et personnages" :
        sort === "news" ? " · derniers changements signalés par le suivi" : " · dernier jalon documenté");
  const signature = JSON.stringify([page, model.version, sort, gpu, query, selected, loading,
    rows.map(({ port, local, measure }) => [port.id, local?.active?.version, local?.candidate?.version, local?.playing, measure])]);
  if (tableKey === signature) return;
  tableKey = signature;
  const heading = '<div class="port-row heading" aria-hidden="true"><span>Port</span><span>GPU</span><span>' +
    (sort === "quality" ? "Rendu" : "FPS en jeu") + '</span><span class="stage-cell">Avancement</span><span></span></div>';
  $("port-list").innerHTML = rows.length ? heading + rows.map(row => portRow(row, sort)).join("") :
    '<p class="empty">' + (loading ? "Ouverture du catalogue…" : "Aucun résultat pour ces filtres.") + "</p>";
}

function portRow({ port, local, makers, measure }, sort) {
  const built = local?.active;
  const release = local?.candidate;
  const actual = built ? (release ? "Mettre à jour" : "Jouer") : "Installer";
  const act = release ? "install-port" : built ? "play" : "details";
  const version = built && release ? built.version + " → " + release.version : built?.version ?? release?.version;
  const foot = measure?.origin?.startsWith("Test local")
    ? measure.low != null && measure.fpsMax == null ? "Bas : " + fmt(measure.low) : "Essai local"
    : measure?.isTracker ? "Suivi communautaire" : "Rapport externe";
  const measured = sort === "quality" ? (measure ? measure.visualDefects + " pts de défaut" : "Non connu") : fps(measure);
  const detail = measure ? [measure.origin, measure.gpu, measure.version].join(" · ") : "Mesure non documentée";
  return '<div class="port-row' + (selected === port.id ? ' selected' : '') + '">' +
    '<button class="port-name" data-act="details" data-port="' + code(port.id) + '" aria-label="Fiche · ' + esc(port.name) + '">' +
    '<strong>' + esc(port.name) + '</strong><small>' + esc([port.author, version].filter(Boolean).join(" · ")) + '</small></button>' +
    '<span class="gpu-pill" title="' + esc(port.gpus.join(" · ")) + '">' + esc(makers.join(" / ") || "Non connu") + '</span>' +
    '<div class="fps" title="' + esc(detail) + '"><strong>' + esc(measured) + '</strong>' +
    (measure && sort !== "quality" ? "<small>" + esc(foot) + "</small>" : "") + '</div>' +
    '<span class="stage-cell"' + (port.tracker ? ' title="Selon le suivi GTA VI PC Race"' : '') + '>' + esc(milestone(port)) + '</span>' +
    '<button class="button row-action' + (actual === "Jouer" ? ' play' : '') + '" data-act="' + act + '" data-port="' +
    code(port.id) + '" aria-label="' + esc(actual + " · " + port.name) + '"' +
    (!built && !local?.candidate ? ' title="' + esc(port.installNote || "Installation automatique indisponible. Voir la fiche.") + '"' : '') +
    (local?.playing ? ' disabled' : '') + '>' + (local?.playing ? "En cours" : actual) + '</button></div>';
}

function link(label, address) {
  return address?.startsWith("https://") ? '<button class="button" data-act="link" data-url="' + code(address) + '">' + esc(label) + '</button>' : "";
}
function action(label, actionName, port = "", extra = "") {
  return '<button class="button" data-act="' + actionName + '" data-port="' + code(port) + '"' + extra + '>' + esc(label) + '</button>';
}

function renderDetail(force = false) {
  const drawer = $("drawer");
  const port = model.ports.find(row => row.id === selected);
  drawer.hidden = !port || page === "settings";
  if (drawer.hidden) return;
  const local = stateOf(port.id);
  const key = JSON.stringify([selected, model.version, local, portMeasures(port.id)]);
  if (!force && key === detailKey) return;
  detailKey = key;
  const top = drawer.scrollTop;
  const measures = portMeasures(port.id);
  drawer.innerHTML = '<div class="drawer-head"><div><h2>' + esc(port.name) + '</h2><p>' +
    esc(port.author + " · " + (local?.active?.version || port.platform || "Xbox Series → Windows")) + '</p></div>' +
    '<button class="button flat" data-act="close-drawer" aria-label="Fermer la fiche">×</button></div>' +
    '<p class="maturity">Dernier stade documenté · ' + esc(milestone(port)) + '</p><p>' + esc(port.description ?? "") + '</p>' +
    link("Dépôt du projet", port.repository) +
    (port.tracker ? '<p>Suivi communautaire · ' + esc(compactTime(port.tracker.updated)) + '</p>' : '') +
    (port.discoveredAt ? '<p>Repéré sur GitHub · Dernière activité du dépôt ' + esc(compactTime(port.discoveredAt)) + '</p>' : '') +
    '<section class="section"><h3>FPS en jeu par GPU</h3>' + fpsByGpu(measures) + '</section>' +
    versions(port, local) +
    '<section class="section"><h3>Rendu et compatibilité</h3><p>' +
    esc(port.gpus.length ? port.gpus.join(" · ") : "GPU de test non documenté.") + '</p>' +
    (port.knownIssues.length ? "<ul>" + port.knownIssues.map(x => "<li>" + esc(x) + "</li>").join("") + "</ul>" :
      "<p>Aucun défaut documenté dans cette fiche.</p>") +
    (port.options.length ? "<p>" + esc(port.options.join(" · ")) + "</p>" : "") + '</section>' +
    '<section class="section"><h3>Détail des essais</h3>' +
    (measures.length ? measures.map(measureHtml).join("") : "<p>Aucune mesure documentée dans cette fiche.</p>") + '</section>';
  drawer.scrollTop = force ? 0 : top;
}

function versions(port, local) {
  if (port.adapter === "tracked") return '<section class="section"><h3>Installation automatique indisponible</h3><p>' +
    esc(port.installNote || "Aucun paquet Windows et aucun parcours de compilation intégrable documentés.") + '</p></section>';
  let out = '<section class="section"><h3>Installation</h3><p>' + esc(port.prerequisites) + '</p>';
  if (local?.remote) out += '<p>' + esc([local.remote.note, local.remote.version ?? local.remote.commit?.slice(0, 7)].filter(Boolean).join(" ")) + '</p>';
  if (local?.active) out += action(local.playing ? "En cours" : "Jouer", "play", port.id, local.playing ? " disabled" : "");
  if (local?.candidate) {
    out += '<p>' + esc((local.candidate.kind === "port-source" ? "Compilation automatique" : "Publication Windows vérifiée") +
      " · " + local.candidate.version) + '</p>';
    out += action(local.active ? "Installer cette version" : "Installer", "install-port", port.id);
  } else if (!local?.active) out += '<p>' + esc(port.installNote || "L’installation automatique reste indisponible.") + '</p>';
  out += action("Importer une version", "import-port", port.id);
  if (local?.installed?.length) {
    out += '<label>Version active<select data-change="activate" data-port="' + code(port.id) + '">' +
      local.installed.map(i => '<option value="' + code(i.version) + '"' + (i.version === local.active?.version ? ' selected' : '') +
      '>' + esc(i.version) + '</option>').join("") + '</select></label>';
    if (local.choice.previous) out += action("Revenir à " + local.choice.previous, "rollback", port.id);
    out += '<label><input type="checkbox" data-change="pin" data-port="' + code(port.id) + '"' + (local.choice.pinned ? " checked" : "") +
      '> Épingler la version active</label><label><input type="checkbox" data-change="auto" data-port="' + code(port.id) + '"' +
      (local.choice.autoUpdate ? " checked" : "") + '> Mises à jour automatiques</label>' +
      consoleOptions(port.id, local.consoleProfile) +
      '<label>Résolution de sortie<select data-change="resolution" data-port="' + code(port.id) + '">' +
      ["", "1280x720", "1600x900", "1920x1080"].map(x => '<option value="' + code(x) + '"' +
        ((local.output ?? "") === x ? " selected" : "") + '>' + esc(x || "Profil du port") + '</option>').join("") +
      "</select></label>" + graphicsOptions(port.id, local.graphics) +
      (local.canSyncSaves ? "" : "<p>Ce moteur utilise un autre format de sauvegarde.</p>") +
      action("Copier une sauvegarde", "copy-save", port.id) +
      (local.hasSaveBackups ? action("Ouvrir les copies de secours", "save-backups", port.id) : "");
  }
  return out + "</section>";
}

function consoleOptions(id, profile) {
  if (!profile) return "";
  const choices = [["", "Profil du port"], ["series-s", "Series S"], ["series-x", "Series X"]];
  const options = choices.map(([value, label]) => '<option value="' + code(value) + '"' +
    (value === (profile.selected ?? "") ? " selected" : "") + '>' + esc(label) + '</option>').join("");
  return '<label>Profil Xbox<select data-change="console-profile" data-port="' + code(id) + '"' +
    (profile.reason ? " disabled" : "") + '>' + options + '</select></label>' +
    (profile.reason ? '<p>' + esc(profile.reason) + '</p>' : '');
}

function graphicsOptions(id, graphics) {
  if (!graphics) return "";
  function select(field, label, options, value) {
    const disabled = !options.some(option => option.value && !option.reason);
    const choices = options.map(option => '<option value="' + code(option.value) + '"' +
      (option.value === (value ?? "") ? " selected" : "") +
      (option.reason ? ' disabled title="' + code(option.reason) + '"' : '') + '>' +
      esc(option.label + (option.reason ? " · indisponible" : "")) + '</option>').join("");
    return '<label>' + esc(label) + '<select data-change="graphics" data-field="' + code(field) +
      '" data-port="' + code(id) + '"' + (disabled ? " disabled" : "") + '>' + choices + '</select></label>';
  }
  const u = graphics.upscalers;
  const f = graphics.frameGeneration;
  const reasons = new Set([u.find(o => o.value === "native")?.reason]);
  if (!u.find(o => o.value === "native")?.reason) {
    reasons.add(u.find(o => o.value === "dlss-quality")?.reason);
    if (graphics.fidelityFx) reasons.add(u.find(o => o.value === "fsr")?.reason);
    if (graphics.streamline) reasons.add(f.find(o => o.value === "dlss-2")?.reason);
    if (graphics.streamline && !f.find(o => o.value === "dlss-2")?.reason)
      reasons.add(f.find(o => o.value === "dlss-3")?.reason);
    if (graphics.fidelityFx) reasons.add(f.find(o => o.value === "fsr-2")?.reason);
    for (const [options, value] of [[u, graphics.preference.upscaler], [f, graphics.preference.frames]]) {
      if (value) reasons.add(options.find(o => o.value === value)?.reason);
    }
  }
  return '<div class="graphics-controls"><h4>Graphismes</h4><p>' + esc(graphics.gpu) + ' · au prochain lancement</p>' +
    select("upscaler", "Upscaling et anticrénelage", u, graphics.preference.upscaler) +
    select("frames", "Génération d’images", f, graphics.preference.frames) +
    [...reasons].filter(Boolean).map(reason => '<p>' + esc(reason) + '</p>').join("") +
    (graphics.streamline ? action("Dossier NVIDIA Streamline", "graphics-streamline", id) : "") +
    (graphics.fidelityFx ? action("Dossier AMD FidelityFX", "graphics-fidelityfx", id) : "") + '</div>';
}

function fpsByGpu(measures) {
  return '<dl class="gpu-results">' + ["NVIDIA", "AMD", "Intel"].map(gpuName => {
    const rows = measures.filter(record => vendor(record.gpu) === gpuName && record.inGame !== false && performance(record) >= 0);
    return '<dt>' + gpuName + '</dt><dd>' + (rows.length ? rows.map(record =>
      '<span><strong>' + esc(fps(record)) + '</strong> · ' + esc(record.isTracker ? "Suivi communautaire" : record.gpu) + '</span>').join("") : "Non connu") + '</dd>';
  }).join("") + '</dl>';
}

function measureHtml(b) {
  const rows = [
    ["GPU", b.gpu], ["CPU", b.cpu], ["Mémoire", b.ram ? b.ram + " Go" : null],
    ["Scène", b.scene], ["Profil", b.resolution], ["Version", b.version],
    ["Point bas", b.low != null && b.fpsMax == null ? fmt(b.low) + " FPS" : null],
    ["Menu", b.menu != null ? fps(b, true) : null], ["Eau", b.water], ["Textures", b.textures],
    ["Éclairage", b.lighting], ["Personnages", b.characters]
  ].filter(pair => pair[1] != null);
  return '<div class="measure"><strong>' + esc(fps(b) + (b.inGame === false ? " · cinématique" : "")) + '</strong><p>' +
    esc(b.origin + " · " + b.date) + '</p><dl>' + rows.map(([k, v]) => "<dt>" + esc(k) + "</dt><dd>" + esc(v) + "</dd>").join("") +
    "</dl>" + (b.notes ? "<p>" + esc(b.notes) + "</p>" : "") +
    (b.reference.startsWith("https://") ? link("Voir la mesure", b.reference) : "<p>" + esc(b.reference) + "</p>") + '</div>';
}

function renderBuild() {
  const canDownload = state?.settings?.buildSourceConfigured === true;
  $("acquire-label").textContent = canDownload ? "Installer le build" : "Importer le build";
  document.querySelector('[data-act="choose-build"]').hidden = !canDownload;
  document.querySelector('[data-act="choose-exe"]').hidden = state?.settings?.executableSourceConfigured !== true;
  const check = state?.build?.check;
  $("build-title").textContent = check?.ready ? "Build Xbox vérifié" : check?.status ?? "Build Xbox";
  const target = $("build-meta");
  target.textContent = state?.build?.path ?? (state?.checking || loading ? "Recherche du dossier…" : "Importer un build local");
  target.title = state?.build?.path ?? "";
  for (const b of document.querySelectorAll('[data-act="acquire"],[data-act="choose-exe"]')) {
    b.disabled = loading || !!state?.transfer;
  }
  const area = $("transfer"), t = state?.transfer, p = t?.progress;
  area.hidden = !t;
  if (!t) return;
  const pct = p?.total ? Math.min(100, 100 * p.received / p.total) : null;
  const stage = t.error || (!t.active ? "Transfert en pause" : p?.stage || "Préparation");
  const label = [stage];
  if (pct != null) label.push(fmt(pct) + " %", size(p.received) + " / " + size(p.total));
  if (t.active && p?.total) label.push("↓ " + size(p.bytesPerSecond) + "/s");
  if (t.active && p?.peers != null) label.push("↑ " + size(p.uploadBytesPerSecond ?? 0) + "/s", p.peers + " pair(s)");
  const html = "<div><p>" + esc(label.join(" · ")) + '</p><progress max="100"' +
    (pct == null ? "" : " value=\"" + pct + "\"") + ' aria-label="Progression du transfert"></progress></div>' +
    action(t.active ? "Pause" : "Reprendre", t.active ? "pause" : "resume") +
    (t.active ? "" : action("Retirer", "dismiss"));
  if (area.dataset.snapshot !== html) {
    area.innerHTML = html;
    area.dataset.snapshot = html;
  }
}

function renderSettings() {
  const s = state?.settings;
  const feed = state?.feed;
  const forks = state?.forkDiscovery;
  const published = state?.publishedCatalog;
  const scanning = state?.scanningVersions;
  const key = JSON.stringify([model.version, feed, forks, published, scanning, s, !!state?.transfer, state?.appUpdate, state?.lastAppUpdate]);
  if (settingsKey === key) return;
  settingsKey = key;
  $("settings").innerHTML = '<h1 id="settings-title">Réglages</h1>' +
    appUpdateSection(state?.appUpdate) +
    '<section class="section"><h2>Catalogue en direct</h2><p>Actualisation au démarrage et toutes les ' +
    esc(feed?.intervalMinutes ?? 15) + ' minutes.</p><p>' +
    esc(feed?.error || (feed?.updating ? "Actualisation en cours…" : feed?.lastSuccess
      ? "Dernière synchronisation · " + compactTime(feed.lastSuccess) : "En attente du premier relevé.")) + '</p>' +
    (feed?.published ? '<p>Relevé du flux · ' + esc(compactTime(feed.published)) + '</p>' : '') +
    (forks ? '<p>' + esc("Recherche de nouveaux forks GitHub toutes les " + forks.intervalHours + " heures.") + '</p><p>' +
      esc(forks.error || (forks.updating ? "Recherche GitHub en cours…" : forks.lastSuccess
        ? "Dernière recherche GitHub · " + compactTime(forks.lastSuccess) : "En attente de la première recherche GitHub.")) + '</p>' : '') +
    action("Actualiser le catalogue", "sync-feed", "", feed?.updating || forks?.updating ? " disabled" : "") +
    link("GTA VI PC Race", feed?.source) + '</section>' +
    '<section class="section"><h2>Versions installables</h2><p>Catalogue ' + esc(state?.catalogVersion ?? "—") + '</p><p>' +
    esc(scanning ? "Recherche de mises à jour en cours…" : published?.error || (published?.checked
      ? "Catalogue GitHub vérifié · " + compactTime(published.checked) : "Catalogue inclus dans VicePort.")) + '</p>' +
    action("Rechercher les mises à jour", "scan", "", scanning ? " disabled" : "") +
    action("Ouvrir le dossier du catalogue", "open-catalog") + '</section>' +
    '<section class="section"><h2>Sauvegardes</h2>' +
    '<label class="option"><input type="checkbox" data-change="save-sync"' +
    (s?.syncSaves === false ? "" : " checked") +
    '> Synchroniser la progression avant de jouer</label>' +
    '<p>Les emplacements les plus récents suivent le joueur entre les ports compatibles. Les anciennes versions remplacées restent dans les copies de secours du port.</p></section>' +
    '<section class="section"><h2>Téléchargements</h2>' +
    '<p class="path">Torrent · ' + esc(s?.torrent ?? "À sélectionner") + '</p>' +
    action("Choisir un fichier torrent", "setting-torrentPath") +
    '<p class="path">Destination · ' + esc(s?.destination ?? "—") + (s?.free == null ? "" : " · " + disk(s.free) + " libres") + '</p>' +
    action("Changer le dossier de téléchargement", "setting-torrentDestination") +
    '<p class="path">Exécutable · ' + esc(s?.exe ?? "À sélectionner") + '</p>' + action("Choisir l’exécutable source", "setting-torrentExecutable") +
    '<p class="path">Moteur BitTorrent · ' + esc(s?.engine ?? "—") + '</p>' + action("Choisir aria2c.exe", "setting-aria2") + '</section>' +
    '<section class="section"><h2>Mesures et journaux</h2>' + action("Importer des mesures JSON", "import-measures") +
    action("Ouvrir le modèle de mesures", "open-template") + action("Ouvrir l’état et les journaux", "open-root") + '</section>';
}

function appUpdateSection(update) {
  if (!update) return "";
  const phase = update.phase;
  const busy = ["checking", "downloading", "restarting"].includes(phase);
  const messages = {
    checking: "Recherche sur GitHub…", current: "VicePort est à jour.",
    available: "Version " + update.available + " disponible.",
    downloading: "Téléchargement de VicePort " + update.available + "…",
    ready: "VicePort " + update.available + " téléchargé et vérifié.",
    restarting: "Installation et redémarrage de VicePort…"
  };
  const status = update.error || messages[phase];
  const transfer = update.progress;
  let html = '<section class="section"><h2>Mise à jour de VicePort</h2><p>Version installée · ' + esc(update.current) + '</p>';
  if (status) html += '<p role="status">' + esc(status) + '</p>';
  if (phase === "downloading" && transfer?.total)
    html += '<progress aria-label="Téléchargement de VicePort" max="' + Number(transfer.total) +
      '" value="' + Number(transfer.received) + '"></progress>';
  if (state?.lastAppUpdate) html += '<p>' + esc(state.lastAppUpdate) + '</p>';
  if (phase === "ready")
    html += action("Installer et redémarrer", "apply-app-update");
  else {
    if (update.available && !busy)
      html += action(phase === "error" ? "Reprendre le téléchargement" : "Télécharger la mise à jour", "download-app-update");
    html += action("Rechercher une version", "check-app-update", "", busy ? " disabled" : "");
  }
  if (phase === "error") html += link("Versions sur GitHub", "https://github.com/delysidemanYT1/viceport/releases/latest");
  return html + '</section>';
}

function render() {
  renderBuild();
  renderLibrary();
  renderDetail();
}

function showPage(next) {
  page = next;
  selected = "";
  for (const button of document.querySelectorAll("[data-page]")) {
    if (button.dataset.page === next) button.setAttribute("aria-current", "page");
    else button.removeAttribute("aria-current");
  }
  $("view").scrollTop = 0;
  render();
}

async function refresh(force = false) {
  if (polling) return;
  polling = true;
  try {
    const snapshot = await service("snapshot");
    if (force || model.version !== snapshot.version) {
      model = await service("catalog");
      tableKey = settingsKey = detailKey = undefined;
    }
    state = snapshot;
    loading = false;
    if (state.appUpdate?.phase === "available" && state.appUpdate.available !== updateShown) {
      updateShown = state.appUpdate.available;
      toast("VicePort " + updateShown + " est disponible dans Réglages.");
    }
    if (state.notice && state.notice !== noticeShown) {
      noticeShown = state.notice;
      if (!state.notice.includes("fichiers contrôlés")) toast(state.notice);
    }
    render();
  } catch (error) {
    if (loading) {
      loading = false;
      $("count").textContent = errorText(error);
      toast(errorText(error));
    }
  } finally { polling = false; }
}

async function dispatch(name, args = {}) {
  const snapshot = await service(name, args);
  if (!snapshot) return;
  state = snapshot;
  if (name === "scan" || name === "import-measures") {
    model = await service("catalog");
    tableKey = settingsKey = detailKey = undefined;
  }
  render();
}

function ask(title, content) {
  const dialog = $("form-dialog");
  dialog.innerHTML = '<form method="dialog"><h2>' + esc(title) + '</h2>' + content +
    '<div class="form-actions"><button class="button" value="cancel" formnovalidate>Annuler</button>' +
    '<button class="button filled" value="accept">Valider</button></div></form>';
  dialog.returnValue = "";
  dialog.showModal();
  return new Promise(resolve => dialog.addEventListener("close", () =>
    resolve(dialog.returnValue === "accept" ? dialog.querySelector("[name=value]")?.value : null), { once: true }));
}

async function act(name, button) {
  const port = button.dataset.port;
  switch (name) {
    case "details":
      selected = port;
      renderLibrary();
      renderDetail(true);
      $("drawer").querySelector('[data-act="close-drawer"]')?.focus();
      return;
    case "close-drawer":
      selected = "";
      render();
      return;
    case "close-toast":
      $("toast").hidden = true;
      return;
    case "open-settings":
      $("toast").hidden = true;
      showPage("settings");
      return;
    case "acquire":
      if (state?.settings?.buildSourceConfigured) {
        await dispatch("acquire");
        return;
      }
      // With no download configured, the primary action imports an existing folder.
    case "choose-build":
    case "choose-exe": {
      const importing = name !== "choose-exe";
      const folder = await pick(true, importing ? "Dossier du build Xbox" : "Dossier de destination de l’exécutable",
        [], state?.build?.path);
      if (folder) await dispatch(importing ? "build" : "exe", { folder });
      return;
    }
    case "import-port": {
      const folder = await pick(true, "Dossier du port");
      if (!folder) return;
      const spec = model.ports.find(p => p.id === port);
      const version = await ask("Version du port", '<input name="value" aria-label="Tag ou commit" required value="' +
        code(spec?.localVersion) + '">');
      if (version) await dispatch("import-port", { port, folder, version: version.trim() });
      return;
    }
    case "copy-save": {
      const folder = await pick(true, "Emplacement SARC à copier", [], stateOf(port)?.saves);
      if (!folder) return;
      const choices = model.ports.filter(p => p.id !== port && stateOf(p.id)?.active);
      if (!choices.length) throw new Error("Installe d’abord un port de destination.");
      const target = await ask("Port de destination", '<select name="value" aria-label="Port de destination">' +
        choices.map(p => '<option value="' + code(p.id) + '">' + esc(p.name) + "</option>").join("") + "</select>");
      if (target) await dispatch("copy-save", { port, folder, target });
      return;
    }
    case "import-measures": {
      const path = await pick(false, "Importer des mesures", [{ name: "Mesures JSON", extensions: ["json"] }]);
      if (path) await dispatch(name, { path });
      return;
    }
    case "link":
      await platform.core.invoke("open_repository", { url: button.dataset.url });
      return;
    case "scan":
      await dispatch("scan");
      toast("Recherche lancée. Les versions détectées apparaissent dans les fiches.");
      return;
    case "graphics-streamline":
    case "graphics-fidelityfx": {
      const component = name.slice("graphics-".length);
      const folder = await pick(true, component === "streamline" ? "Choisir le dossier NVIDIA Streamline" : "Choisir le dossier AMD FidelityFX");
      if (folder) await dispatch("graphics-component", { component, folder });
      return;
    }
    default:
      if (name.startsWith("setting-")) {
        const key = name.slice(8);
        const directory = key === "torrentDestination";
        const filters = directory ? [] : key === "torrentPath" ? [{ name: "Torrent", extensions: ["torrent"] }]
          : [{ name: "Exécutable", extensions: ["exe"] }];
        const path = await pick(directory, "Choisir un chemin", filters);
        if (path) await dispatch("setting", { key, path });
      } else await dispatch(name, port ? { port } : {});
  }
}

document.addEventListener("click", async event => {
  const button = event.target.closest("button");
  if (!button || button.disabled) return;
  const d = button.dataset;
  try {
    if (d.window) { await windowApi?.[d.window](); return; }
    if (d.page) { showPage(d.page); return; }
    if (d.gpu) {
      gpu = d.gpu;
      for (const item of $("gpu-filters").querySelectorAll("button")) item.setAttribute("aria-pressed", item.dataset.gpu === gpu);
      renderLibrary();
      return;
    }
    if (d.act) await act(d.act, button);
  } catch (error) { toast(errorText(error), d.act === "acquire"); }
});
document.addEventListener("change", async event => {
  const control = event.target;
  const name = control.dataset.change;
  if (!name) return;
  try {
    await dispatch(name, { port: control.dataset.port, field: control.dataset.field,
      enabled: control.checked, version: control.value, value: control.value || null });
  } catch (error) { toast(errorText(error)); }
});
$("search").addEventListener("input", renderLibrary);
$("sort").addEventListener("change", renderLibrary);
$("title-drag").addEventListener("mousedown", event => {
  if (event.button !== 0) return;
  if (event.detail === 2) windowApi?.toggleMaximize().catch(error => toast(errorText(error)));
  else windowApi?.startDragging().catch(error => toast(errorText(error)));
});
document.addEventListener("keydown", event => {
  if (event.ctrlKey && event.key.toLowerCase() === "k") {
    event.preventDefault();
    if (page === "settings") showPage("catalog");
    $("search").focus();
  }
  if (event.key === "Escape" && !$("form-dialog").open && selected) {
    selected = "";
    render();
  }
});

(async () => {
  await refresh(true);
  if (!state) return;
  setInterval(refresh, 650);
})();
