// Dashboard localization (English and Japanese). No library or build step.
// The choice ("auto", "en" or "ja") is saved per browser and reloads the page on change.
const storageKey = "serverpulse-lang";

export function getLanguageSetting() {
  try {
    const value = localStorage.getItem(storageKey);
    return value === "en" || value === "ja" ? value : "auto";
  } catch {
    return "auto";
  }
}

export function setLanguageSetting(value) {
  try {
    if (value === "auto") localStorage.removeItem(storageKey);
    else localStorage.setItem(storageKey, value);
  } catch {
    // Without storage the choice lasts until the page is reloaded.
  }
}

export function getLanguage() {
  const setting = getLanguageSetting();
  if (setting === "en" || setting === "ja") return setting;
  const nav = (typeof navigator !== "undefined" ? (navigator.language || "") : "").toLowerCase();
  return nav.startsWith("ja") ? "ja" : "en";
}

export function getLocale() {
  return getLanguage() === "ja" ? "ja-JP" : undefined;
}

export function applyDocumentLang() {
  if (typeof document !== "undefined") {
    document.documentElement.lang = getLanguage();
  }
}

const en = {
  // Header & Display menu
  "header.theme.light": "Light theme",
  "header.theme.dark": "Dark theme",
  "header.display": "Display",
  "header.display.language": "Language",
  "header.display.time": "Time format",
  "header.lang.auto": "Auto",
  "header.lang.en": "English",
  "header.lang.ja": "日本語",
  "header.time.auto": "Auto",
  "header.time.12": "12 h",
  "header.time.24": "24 h",
  "header.manage": "Manage",
  "header.connecting": "Connecting…",
  "header.live": "Live connection",
  "header.reconnecting": "Reconnecting…",
  "header.noscript": "Enable JavaScript to view live server metrics.",

  // Status badges
  "status.online": "Online",
  "status.offline": "Offline",
  "status.unknown": "Unknown",
  "status.running": "Running",
  "status.stopped": "Stopped",
  "status.paused": "Paused",
  "status.healthy": "Healthy",
  "status.warning": "Warning",
  "status.unhealthy": "Unhealthy",

  // Overview
  "overview.title": "Server overview",
  "overview.summary": "{online} online · {offline} offline",
  "overview.filterPlaceholder": "Filter computers (Ctrl+K)",
  "overview.filterAria": "Filter computers",
  "overview.filterCount": "{shown} of {total} shown",
  "overview.layout.list": "List view",
  "overview.layout.cards": "Card view",
  "overview.group.other": "Other",
  "overview.updateAvailable": "Update available",
  "overview.lastSeen": "Last seen {time}",
  "overview.awaitingReport": "Awaiting first report",
  "overview.alertLevels": "Alert levels",
  "overview.alertLevelsFor": "Alert levels for {name}",
  "overview.battery": "Battery {pct}",
  "overview.batteryCharging": "Battery {pct} charging",
  "overview.uptimeUnavailable": "Uptime unavailable",
  "overview.uptimeDays": "Up {d}d {h}h",
  "overview.uptimeHours": "Up {h}h {m}m",
  "overview.uptimeMinutes": "Up {m}m",

  // Alerts
  "alerts.title": "Alerts",
  "alerts.recentRecoveries": "Recent recoveries",
  "alerts.type.nodeOffline": "Node offline",
  "alerts.type.highCpu": "Sustained high CPU",
  "alerts.type.highMemory": "Sustained high memory",
  "alerts.type.driveCapacity": "Drive capacity high",
  "alerts.type.serviceStopped": "Windows service stopped",
  "alerts.type.default": "Server alert",
  "alerts.stale": "Readings are stale",
  "alerts.viewMetrics": "View metrics for {name}",
  "hourly.inProgress": "In progress",
  "hourly.aboveThreshold": "above {pct}%",
  "hourly.unavailable": "Unavailable",
  "hourly.observed": "{duration} observed",

  // Network checks (Ping)
  "ping.title": "Network checks",
  "ping.summaryOk": "{total} answering",
  "ping.summaryDown": "{down} of {total} not answering",
  "ping.checking": "Checking",
  "ping.up": "Up",
  "ping.down": "Down",
  "ping.noLoss": "no loss",
  "ping.loss": "{pct}% lost",
  "ping.latency": "Latency",

  // Detail view
  "detail.back": "← All computers",
  "detail.range.1h": "1 h",
  "detail.range.24h": "24 h",
  "detail.range.7d": "7 d",
  "detail.range.30d": "30 d",
  "detail.series.both": "Avg + max",
  "detail.series.avg": "Average",
  "detail.series.max": "Max",
  "detail.tab.live": "Live metrics",
  "detail.tab.hourly": "Hourly Peaks",
  "detail.chartError": "Charts could not load. Current readings are available below.",
  "detail.historyLoading": "Loading history…",
  "detail.historyEmpty": "No history is recorded for this range yet. It builds up while the Hub keeps running.",
  "detail.historyRefreshFailed": "Could not refresh history ({error}). Showing the last update.",
  "detail.summary.cpu": "CPU",
  "detail.summary.gpu": "GPU",
  "detail.summary.memory": "Memory",
  "detail.summary.network": "Network",
  "detail.summary.drives": "Drives",
  "detail.summary.healthy": "{count} healthy",
  "detail.summary.volumes": "{count} vol",

  // Charts
  "chart.cpu": "CPU usage",
  "chart.gpu": "GPU",
  "chart.memory": "Memory usage",
  "chart.network": "Network",
  "chart.diskIo": "Disk I/O",
  "chart.usage": "Usage",
  "chart.temp": "Temp",
  "chart.memoryLegend": "Memory",
  "chart.read": "Read",
  "chart.write": "Write",
  "chart.download": "Download",
  "chart.upload": "Upload",
  "chart.noDrives": "No drives",
  "chart.noInterfaces": "No interfaces",
  "chart.noGpu": "No GPU",
  "chart.logicalCores": "{count} logical cores",
  "chart.peak": "{label} peak",

  // Storage
  "storage.title": "Storage",
  "storage.volumes": "Volumes",
  "storage.physicalDrives": "Physical drives",
  "storage.hint": "Click a volume to chart its read/write; click a drive for full S.M.A.R.T.",
  "storage.summaryVolumes": "{count} volumes",
  "storage.summaryVolumeOne": "1 volume",
  "storage.summaryDrives": "{healthy} of {total} drives healthy",
  "storage.summaryDriveOne": "{healthy} of 1 drive healthy",
  "storage.idle": "idle",
  "storage.type": "Type",
  "storage.size": "Size",
  "storage.temperature": "Temperature",
  "storage.poweredOn": "Powered on",
  "storage.startStop": "Start/stop cycles",
  "storage.wear": "Wear",
  "storage.errors": "Errors (r/w)",
  "storage.firmware": "Firmware",

  // Sidebar / Roles / Diagnostics
  "side.windowsServices": "Windows services",
  "side.otherSensors": "Other sensors",
  "side.system": "System",
  "side.processor": "Processor",
  "side.pageFile": "Page file in use",
  "side.processorQueue": "Processor queue",
  "side.awaitingReport": "Awaiting a report.",
  "side.collectionDisabled": "Collection disabled.",
  "side.roleTrends": "Role history",
  "side.vmCpu": "VM CPU usage",
  "side.sqlConnections": "SQL connections",
  "side.smbSessions": "SMB sessions",
  "side.noObservations": "No observations in the last hour.",
  "side.diagnosticsTitle": "Collector diagnostics · {count} unavailable",
  "module.warmingUp": "Collecting first readings…",
  "module.ok": "Sampled",
  "module.partial": "Some readings unavailable",
  "module.unavailable": "Collection unavailable",
  "module.stale": "Stale",

  // Hourly peaks
  "hourly.sortBy": "Sort by",
  "hourly.sort.recent": "Most recent",
  "hourly.sort.peak": "Highest CPU peak",
  "hourly.sort.duration": "Longest above CPU threshold",
  "hourly.storageWarning": "History storage is unavailable. New summaries are currently held in memory.",
  "hourly.coverageNote": "Durations are estimates based on available samples.",
  "hourly.col.hour": "Hour",
  "hourly.col.avgCpu": "Avg CPU",
  "hourly.col.peakCpu": "Peak CPU",
  "hourly.col.aboveThreshold": "Above CPU threshold",
  "hourly.col.avgRam": "Avg RAM",
  "hourly.col.peakRam": "Peak RAM",
  "hourly.col.coverage": "Coverage",
  "hourly.col.hottestZone": "Hottest zone",
  "hourly.col.thermalLimiting": "Thermal limiting",

  // Dialogs
  "dialog.signIn": "Sign in",
  "dialog.signOut": "Sign out ({user})",
  "dialog.setupSignIn": "Set up sign-in",
  "dialog.createAdmin": "Create the administrator",
  "dialog.createAccount": "Create account",
  "dialog.authHintSetup": "Enter the setup code from data\\setup-code.txt in the Hub's install folder (the Hub setup can show it), then choose a name and a password of at least 10 characters.",
  "dialog.authHintLocked": "Sign in to view the dashboard.",
  "dialog.authHintAdmin": "Administrators sign in here to approve and manage computers.",
  "dialog.pendingApproval": "{count} waiting for approval",
  "dialog.setupCode": "Setup code",
  "dialog.name": "Name",
  "dialog.password": "Password",
  "dialog.cancel": "Cancel",
  "dialog.confirm": "Confirm",
  "dialog.close": "Close",
  "dialog.manage": "Manage",
  "manage.tab.computers": "Computers",
  "manage.tab.checks": "Network checks",
  "manage.tab.accounts": "Accounts",
  "manage.tab.updates": "Updates",
  "manage.tab.settings": "Settings",
  "error.tooManyAttempts": "Too many attempts. Wait a few minutes and try again.",
  "error.http": "The Hub answered HTTP {status}."
};

const ja = {
  // Header & Display menu
  "header.theme.light": "ライトテーマ",
  "header.theme.dark": "ダークテーマ",
  "header.display": "表示",
  "header.display.language": "言語",
  "header.display.time": "時刻形式",
  "header.lang.auto": "自動",
  "header.lang.en": "English",
  "header.lang.ja": "日本語",
  "header.time.auto": "自動",
  "header.time.12": "12時間",
  "header.time.24": "24時間",
  "header.manage": "管理",
  "header.connecting": "接続中…",
  "header.live": "接続中",
  "header.reconnecting": "再接続中…",
  "header.noscript": "ライブのサーバー指標を表示するには JavaScript を有効にしてください。",

  // Status badges
  "status.online": "オンライン",
  "status.offline": "オフライン",
  "status.unknown": "不明",
  "status.running": "実行中",
  "status.stopped": "停止",
  "status.paused": "一時停止",
  "status.healthy": "正常",
  "status.warning": "警告",
  "status.unhealthy": "異常",

  // Overview
  "overview.title": "サーバー一覧",
  "overview.summary": "{online} 台オンライン · {offline} 台オフライン",
  "overview.filterPlaceholder": "コンピューターを検索 (Ctrl+K)",
  "overview.filterAria": "コンピューターを検索",
  "overview.filterCount": "{total} 台中 {shown} 台を表示",
  "overview.layout.list": "リスト表示",
  "overview.layout.cards": "カード表示",
  "overview.group.other": "その他",
  "overview.updateAvailable": "更新あり",
  "overview.lastSeen": "最終応答 {time}",
  "overview.awaitingReport": "初回レポート待ち",
  "overview.alertLevels": "アラートしきい値",
  "overview.alertLevelsFor": "{name} のアラートしきい値",
  "overview.battery": "バッテリー {pct}",
  "overview.batteryCharging": "バッテリー {pct} (充電中)",
  "overview.uptimeUnavailable": "稼働時間なし",
  "overview.uptimeDays": "稼働 {d}日 {h}時間",
  "overview.uptimeHours": "稼働 {h}時間 {m}分",
  "overview.uptimeMinutes": "稼働 {m}分",

  // Alerts
  "alerts.title": "アラート",
  "alerts.recentRecoveries": "最近の復旧",
  "alerts.type.nodeOffline": "ノードオフライン",
  "alerts.type.highCpu": "CPU 高負荷が継続",
  "alerts.type.highMemory": "メモリ高使用率が継続",
  "alerts.type.driveCapacity": "ドライブ空き容量低下",
  "alerts.type.serviceStopped": "Windows サービス停止",
  "alerts.type.default": "サーバーアラート",
  "alerts.stale": "古いデータ",
  "alerts.viewMetrics": "{name} の指標を表示",
  "hourly.inProgress": "集計中",
  "hourly.aboveThreshold": "{pct}% 超",
  "hourly.unavailable": "取得不可",
  "hourly.observed": "{duration} 観測",

  // Network checks (Ping)
  "ping.title": "ネットワークチェック",
  "ping.summaryOk": "{total} 件応答中",
  "ping.summaryDown": "{total} 件中 {down} 件無応答",
  "ping.checking": "確認中",
  "ping.up": "応答あり",
  "ping.down": "無応答",
  "ping.noLoss": "ロスなし",
  "ping.loss": "ロス {pct}%",
  "ping.latency": "レイテンシ",

  // Detail view
  "detail.back": "← すべてのコンピューター",
  "detail.range.1h": "1時間",
  "detail.range.24h": "24時間",
  "detail.range.7d": "7日",
  "detail.range.30d": "30日",
  "detail.series.both": "平均 + 最大",
  "detail.series.avg": "平均",
  "detail.series.max": "最大",
  "detail.tab.live": "ライブ指標",
  "detail.tab.hourly": "時間別ピーク",
  "detail.chartError": "グラフを読み込めませんでした。現在の値は下に表示されています。",
  "detail.historyLoading": "履歴を読み込み中…",
  "detail.historyEmpty": "この期間の履歴はまだありません。Hub の稼働とともに蓄積されます。",
  "detail.historyRefreshFailed": "履歴を更新できませんでした ({error})。前回の値を表示しています。",
  "detail.summary.cpu": "CPU",
  "detail.summary.gpu": "GPU",
  "detail.summary.memory": "メモリ",
  "detail.summary.network": "ネットワーク",
  "detail.summary.drives": "ドライブ",
  "detail.summary.healthy": "正常 {count}",
  "detail.summary.volumes": "{count} ボリューム",

  // Charts
  "chart.cpu": "CPU 使用率",
  "chart.gpu": "GPU",
  "chart.memory": "メモリ使用率",
  "chart.network": "ネットワーク",
  "chart.diskIo": "ディスク I/O",
  "chart.usage": "使用率",
  "chart.temp": "温度",
  "chart.memoryLegend": "メモリ",
  "chart.read": "読み込み",
  "chart.write": "書き込み",
  "chart.download": "ダウンロード",
  "chart.upload": "アップロード",
  "chart.noDrives": "ドライブなし",
  "chart.noInterfaces": "インターフェースなし",
  "chart.noGpu": "GPU なし",
  "chart.logicalCores": "{count} 論理コア",
  "chart.peak": "{label} 最大",

  // Storage
  "storage.title": "ストレージ",
  "storage.volumes": "ボリューム",
  "storage.physicalDrives": "物理ドライブ",
  "storage.hint": "ボリュームをクリックして I/O グラフを表示、ドライブをクリックして S.M.A.R.T. 詳細を表示します。",
  "storage.summaryVolumes": "{count} ボリューム",
  "storage.summaryVolumeOne": "1 ボリューム",
  "storage.summaryDrives": "物理ドライブ {healthy}/{total} 正常",
  "storage.summaryDriveOne": "物理ドライブ {healthy}/1 正常",
  "storage.idle": "待機中",
  "storage.type": "種類",
  "storage.size": "容量",
  "storage.temperature": "温度",
  "storage.poweredOn": "通電時間",
  "storage.startStop": "電源投入回数",
  "storage.wear": "摩耗度",
  "storage.errors": "エラー (読/書)",
  "storage.firmware": "ファームウェア",

  // Sidebar / Roles / Diagnostics
  "side.windowsServices": "Windows サービス",
  "side.otherSensors": "その他のセンサー",
  "side.system": "システム",
  "side.processor": "プロセッサー",
  "side.pageFile": "ページファイル使用率",
  "side.processorQueue": "プロセッサーキュー",
  "side.awaitingReport": "レポート待ち。",
  "side.collectionDisabled": "収集は無効です。",
  "side.roleTrends": "ロール履歴",
  "side.vmCpu": "VM CPU 使用率",
  "side.sqlConnections": "SQL 接続数",
  "side.smbSessions": "SMB セッション",
  "side.noObservations": "直近1時間のデータはありません。",
  "side.diagnosticsTitle": "収集診断 · {count} 件取得不可",
  "module.warmingUp": "初回読み取り中…",
  "module.ok": "取得済み",
  "module.partial": "一部の値を取得できません",
  "module.unavailable": "取得できません",
  "module.stale": "古いデータ",

  // Hourly peaks
  "hourly.sortBy": "並び替え",
  "hourly.sort.recent": "新しい順",
  "hourly.sort.peak": "CPU ピークが高い順",
  "hourly.sort.duration": "しきい値超過が長い順",
  "hourly.storageWarning": "履歴ストレージが利用できません。新しい集計は現在メモリ上に保持されています。",
  "hourly.coverageNote": "時間は取得できたサンプルからの推定値です。",
  "hourly.col.hour": "時刻",
  "hourly.col.avgCpu": "平均 CPU",
  "hourly.col.peakCpu": "ピーク CPU",
  "hourly.col.aboveThreshold": "しきい値超過",
  "hourly.col.avgRam": "平均 RAM",
  "hourly.col.peakRam": "ピーク RAM",
  "hourly.col.coverage": "カバレッジ",
  "hourly.col.hottestZone": "最高温度ゾーン",
  "hourly.col.thermalLimiting": "サーマル制限",

  // Dialogs
  "dialog.signIn": "サインイン",
  "dialog.signOut": "サインアウト ({user})",
  "dialog.setupSignIn": "サインイン設定",
  "dialog.createAdmin": "管理者アカウントの作成",
  "dialog.createAccount": "アカウント作成",
  "dialog.authHintSetup": "Hub のインストールフォルダー内にある data\\setup-code.txt のセットアップコードを入力し、名前と10文字以上のパスワードを設定してください。",
  "dialog.authHintLocked": "ダッシュボードを表示するにはサインインしてください。",
  "dialog.authHintAdmin": "コンピューターの承認と管理を行うには管理者としてサインインしてください。",
  "dialog.pendingApproval": "{count} 台承認待ち",
  "dialog.setupCode": "セットアップコード",
  "dialog.name": "名前",
  "dialog.password": "パスワード",
  "dialog.cancel": "キャンセル",
  "dialog.confirm": "確認",
  "dialog.close": "閉じる",
  "dialog.manage": "管理",
  "manage.tab.computers": "コンピューター",
  "manage.tab.checks": "ネットワークチェック",
  "manage.tab.accounts": "アカウント",
  "manage.tab.updates": "更新",
  "manage.tab.settings": "設定",
  "error.tooManyAttempts": "試行回数が多すぎます。数分待ってから再度お試しください。",
  "error.http": "Hub が HTTP {status} を返しました。"
};

export const dictionaries = { en, ja };

export function t(key, params) {
  const lang = getLanguage();
  const dict = dictionaries[lang] ?? en;
  let text = Object.hasOwn(dict, key) ? dict[key] : (Object.hasOwn(en, key) ? en[key] : key);
  if (params) {
    for (const [name, value] of Object.entries(params)) {
      text = text.replaceAll(`{${name}}`, String(value ?? ""));
    }
  }
  return text;
}

export function applyTranslations(root = document) {
  for (const el of root.querySelectorAll("[data-i18n]")) {
    el.textContent = t(el.dataset.i18n);
  }
  for (const el of root.querySelectorAll("[data-i18n-placeholder]")) {
    el.placeholder = t(el.dataset.i18nPlaceholder);
  }
  for (const el of root.querySelectorAll("[data-i18n-aria-label]")) {
    el.setAttribute("aria-label", t(el.dataset.i18nAriaLabel));
  }
  for (const el of root.querySelectorAll("[data-i18n-title]")) {
    el.title = t(el.dataset.i18nTitle);
  }
}
