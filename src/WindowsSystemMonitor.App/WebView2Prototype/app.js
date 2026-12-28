(() => {
  "use strict";

  const definitions = [
    { id: "cpu.temperature", name: "Температура CPU", unit: "°C", icon: "▦", accent: "#78b9e8" },
    { id: "cpu.load", name: "Загрузка CPU", unit: "%", icon: "◉", accent: "#78b9e8" },
    { id: "gpu.temperature", name: "Температура GPU", unit: "°C", icon: "▣", accent: "#b09bff" },
    { id: "gpu.load", name: "Загрузка GPU", unit: "%", icon: "◉", accent: "#b09bff" },
    { id: "gpu.memory", name: "Видеопамять VRAM", unit: "ГБ", icon: "▤", accent: "#b09bff" },
    { id: "memory.usage", name: "Оперативная память", unit: "%", icon: "▥", accent: "#78c7d6" },
    { id: "cpu.frequency", name: "Частота CPU", unit: "МГц", icon: "∿", accent: "#78b9e8" },
    { id: "storage.temperature", name: "Температура SSD", unit: "°C", icon: "▱", accent: "#76c9aa" },
    { id: "network.throughput", name: "Скорость сети", unit: "Мбит/с", icon: "⌁", accent: "#a99aff" }
  ];

  const metricsRoot = document.getElementById("metrics");
  const statusText = document.getElementById("statusText");
  const footer = document.querySelector(".footer");
  const settingsPanel = document.getElementById("settingsPanel");
  const history = new Map();
  const cards = new Map();
  let orderedIds = loadOrder();
  let draggedId = null;

  function loadOrder() {
    try {
      const saved = JSON.parse(localStorage.getItem("prototype.cardOrder") || "null");
      if (Array.isArray(saved)) {
        const known = definitions.map(item => item.id);
        return [...saved.filter(id => known.includes(id)), ...known.filter(id => !saved.includes(id))];
      }
    } catch (_) { /* Ignore malformed prototype preferences. */ }
    return definitions.map(item => item.id);
  }

  function createCard(definition) {
    const card = document.createElement("article");
    card.className = "metric-card unavailable";
    card.draggable = true;
    card.dataset.id = definition.id;
    card.style.setProperty("--metric-accent", definition.accent);

    const icon = document.createElement("div");
    icon.className = "metric-icon";
    icon.textContent = definition.icon;

    const info = document.createElement("div");
    info.className = "metric-info";
    const name = document.createElement("div");
    name.className = "metric-name";
    name.textContent = definition.name;
    const reading = document.createElement("div");
    reading.className = "metric-reading";
    const value = document.createElement("span");
    value.className = "metric-value";
    value.textContent = "—";
    const unit = document.createElement("span");
    unit.className = "metric-unit";
    unit.textContent = definition.unit;
    reading.append(value, unit);
    const state = document.createElement("div");
    state.className = "metric-state";
    state.textContent = "Ожидание показаний";
    info.append(name, reading, state);

    const chart = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    chart.setAttribute("viewBox", "0 0 100 28");
    chart.setAttribute("preserveAspectRatio", "none");
    chart.classList.add("metric-chart");
    const glow = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
    glow.classList.add("chart-glow");
    const line = document.createElementNS("http://www.w3.org/2000/svg", "polyline");
    chart.append(glow, line);

    card.append(icon, info, chart);
    card.addEventListener("dragstart", onDragStart);
    card.addEventListener("dragover", onDragOver);
    card.addEventListener("dragleave", () => card.classList.remove("drag-over"));
    card.addEventListener("drop", onDrop);
    card.addEventListener("dragend", onDragEnd);
    cards.set(definition.id, { card, value, unit, state, line, glow });
    return card;
  }

  function buildCards() {
    metricsRoot.replaceChildren();
    for (const id of orderedIds) {
      const definition = definitions.find(item => item.id === id);
      if (definition) metricsRoot.append(createCard(definition));
    }
  }

  function updateMetric(metric) {
    const target = cards.get(metric.id);
    if (!target) return;
    target.value.textContent = metric.available ? metric.value : "—";
    target.unit.textContent = metric.unit || "";
    target.state.textContent = metric.state || (metric.available ? "Датчик доступен" : "Нет актуального показания");
    target.card.classList.toggle("unavailable", !metric.available);

    if (metric.available) {
      const numeric = Number(String(metric.value).replace(",", "."));
      if (Number.isFinite(numeric)) {
        const points = history.get(metric.id) || [];
        points.push(numeric);
        if (points.length > 36) points.shift();
        history.set(metric.id, points);
        if (points.length > 1) {
          const min = Math.min(...points);
          const max = Math.max(...points);
          const range = Math.max(max - min, 0.001);
          const coords = points.map((point, index) => {
            const x = index * 100 / (points.length - 1);
            const y = 24 - ((point - min) / range) * 19;
            return x.toFixed(1) + "," + y.toFixed(1);
          }).join(" ");
          target.line.setAttribute("points", coords);
          target.glow.setAttribute("points", coords);
        }
      }
    } else {
      history.delete(metric.id);
      target.line.setAttribute("points", "");
      target.glow.setAttribute("points", "");
    }
  }

  function onDragStart(event) {
    draggedId = event.currentTarget.dataset.id;
    event.currentTarget.classList.add("dragging");
    event.dataTransfer.effectAllowed = "move";
    event.dataTransfer.setData("text/plain", draggedId);
  }

  function onDragOver(event) {
    event.preventDefault();
    if (event.currentTarget.dataset.id !== draggedId)
      event.currentTarget.classList.add("drag-over");
  }

  function onDrop(event) {
    event.preventDefault();
    const targetId = event.currentTarget.dataset.id;
    if (!draggedId || targetId === draggedId) return;
    const from = orderedIds.indexOf(draggedId);
    const to = orderedIds.indexOf(targetId);
    if (from < 0 || to < 0) return;
    orderedIds.splice(from, 1);
    orderedIds.splice(to, 0, draggedId);
    localStorage.setItem("prototype.cardOrder", JSON.stringify(orderedIds));
    buildCards();
  }

  function onDragEnd() {
    draggedId = null;
    for (const { card } of cards.values())
      card.classList.remove("dragging", "drag-over");
  }

  function bindRange(id, variable, scale = value => value) {
    const control = document.getElementById(id);
    const key = "prototype." + id;
    const saved = localStorage.getItem(key);
    if (saved !== null) control.value = saved;
    const apply = () => {
      document.documentElement.style.setProperty(variable, scale(Number(control.value)));
      localStorage.setItem(key, control.value);
    };
    control.addEventListener("input", apply);
    apply();
  }

  document.getElementById("settingsButton").addEventListener("click", () => {
    settingsPanel.hidden = !settingsPanel.hidden;
  });
  bindRange("panelOpacity", "--panel-alpha", value => (value / 100).toFixed(2));
  bindRange("cardOpacity", "--card-alpha", value => (value / 100).toFixed(2));
  bindRange("cardGap", "--card-gap", value => value + "px");

  buildCards();

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener("message", event => {
      const message = event.data;
      if (message.type === "telemetry") {
        for (const metric of message.metrics) updateMetric(metric);
        const active = message.metrics.filter(metric => metric.available).length;
        statusText.textContent = active
          ? "Доступно показателей: " + active
          : "Ожидание первых показаний датчиков";
        footer.classList.remove("error");
      } else if (message.type === "telemetry-error") {
        statusText.textContent = message.message || "Ошибка телеметрии";
        footer.classList.add("error");
      }
    });
  } else {
    statusText.textContent = "Откройте этот интерфейс через WebView2";
  }
})();
