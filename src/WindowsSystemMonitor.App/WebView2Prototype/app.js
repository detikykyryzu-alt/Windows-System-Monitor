(() => {
  "use strict";

  const root = document.documentElement;
  const metricsRoot = document.getElementById("metrics");
  const statusText = document.getElementById("statusText");
  const footer = document.querySelector(".footer");
  const settingsPanel = document.getElementById("settingsPanel");
  const catalogList = document.getElementById("catalogList");
  const catalogCount = document.getElementById("catalogCount");
  const catalogSearch = document.getElementById("catalogSearch");
  const catalogCategory = document.getElementById("catalogCategory");
  const history = new Map();
  const cards = new Map();
  const defaultAccents = {
    "Процессор": "#78b9e8",
    "Видеокарта": "#b09bff",
    "Память": "#78c7d6",
    "Накопитель": "#76c9aa",
    "Сеть": "#a99aff",
    "Охлаждение": "#76c9aa"
  };
  let allMetrics = [];
  let metricsById = new Map();
  let orderedIds = loadOrder();
  let draggedId = null;
  let catalogSignature = "";
  let settingsApplied = false;
  let catalogVisible = false;

  function postToHost(message) {
    if (window.chrome && window.chrome.webview)
      window.chrome.webview.postMessage(message);
  }

  function loadOrder() {
    try {
      const saved = JSON.parse(localStorage.getItem("prototype.cardOrder") || "[]");
      return Array.isArray(saved) ? saved.filter(id => typeof id === "string") : [];
    } catch (_) {
      return [];
    }
  }

  function saveOrder() {
    localStorage.setItem("prototype.cardOrder", JSON.stringify(orderedIds));
  }

  function iconFor(metric) {
    if (metric.sensorType === "Fan") return "◌";
    if (metric.sensorType === "Temperature") return "♨";
    if (metric.sensorType === "Load") return "◉";
    if (metric.sensorType === "Clock" || metric.sensorType === "Frequency") return "∿";
    if (metric.category === "Видеокарта") return "▣";
    if (metric.category === "Память") return "▥";
    if (metric.category === "Накопитель") return "▱";
    if (metric.category === "Сеть") return "⌁";
    return "▦";
  }

  function accentFor(metric) {
    return defaultAccents[metric.category] || "#9baed0";
  }

  function isVisible(metric) {
    return metric.visible === true;
  }

  function normalizeOrder() {
    const available = allMetrics.filter(isVisible).map(metric => metric.id);
    const availableSet = new Set(available);
    orderedIds = orderedIds.filter(id => availableSet.has(id));
    for (const id of available) {
      if (!orderedIds.includes(id)) orderedIds.push(id);
    }
    saveOrder();
  }

  function createCard(metric) {
    const card = document.createElement("article");
    card.className = "metric-card unavailable";
    card.draggable = true;
    card.dataset.id = metric.id;
    card.style.setProperty("--metric-accent", accentFor(metric));

    const icon = document.createElement("div");
    icon.className = "metric-icon";
    icon.textContent = iconFor(metric);

    const info = document.createElement("div");
    info.className = "metric-info";
    const name = document.createElement("div");
    name.className = "metric-name";
    name.title = metric.name;
    name.textContent = metric.name;
    const reading = document.createElement("div");
    reading.className = "metric-reading";
    const value = document.createElement("span");
    value.className = "metric-value";
    value.textContent = "—";
    const unit = document.createElement("span");
    unit.className = "metric-unit";
    unit.textContent = metric.unit || "";
    reading.append(value, unit);
    const state = document.createElement("div");
    state.className = "metric-state";
    state.textContent = metric.state || "Ожидание показаний";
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
    cards.set(metric.id, { card, value, unit, state, line, glow });
    return card;
  }

  function drawChart(id, target) {
    const points = history.get(id) || [];
    if (points.length < 2) {
      target.line.setAttribute("points", "");
      target.glow.setAttribute("points", "");
      return;
    }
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
        if (points.length > 60) points.shift();
        history.set(metric.id, points);
        drawChart(metric.id, target);
      }
    } else {
      history.delete(metric.id);
      drawChart(metric.id, target);
    }
  }

  function renderCards() {
    normalizeOrder();
    cards.clear();
    metricsRoot.replaceChildren();
    for (const id of orderedIds) {
      const metric = metricsById.get(id);
      if (!metric || !isVisible(metric)) continue;
      metricsRoot.append(createCard(metric));
    }
    for (const metric of allMetrics) {
      if (isVisible(metric)) updateMetric(metric);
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
    saveOrder();
    renderCards();
  }

  function onDragEnd() {
    draggedId = null;
    for (const { card } of cards.values())
      card.classList.remove("dragging", "drag-over");
  }

  function renderCategoryOptions() {
    const selected = catalogCategory.value;
    const categories = [...new Set(allMetrics.map(metric => metric.category).filter(Boolean))]
      .sort((a, b) => a.localeCompare(b, "ru"));
    catalogCategory.replaceChildren();
    const allOption = document.createElement("option");
    allOption.value = "";
    allOption.textContent = "Все категории";
    catalogCategory.append(allOption);
    for (const category of categories) {
      const option = document.createElement("option");
      option.value = category;
      option.textContent = category;
      catalogCategory.append(option);
    }
    if (categories.includes(selected)) catalogCategory.value = selected;
  }

  function renderCatalog() {
    const query = catalogSearch.value.trim().toLocaleLowerCase("ru");
    const category = catalogCategory.value;
    const filtered = allMetrics.filter(metric => {
      const searchable = (metric.name + " " + (metric.hardwareName || "") + " " + (metric.category || "")).toLocaleLowerCase("ru");
      return (!query || searchable.includes(query)) && (!category || metric.category === category);
    });
    catalogList.replaceChildren();
    for (const metric of filtered) {
      const label = document.createElement("label");
      label.className = "catalog-item";
      const checkbox = document.createElement("input");
      checkbox.type = "checkbox";
      checkbox.checked = isVisible(metric);
      checkbox.addEventListener("change", () => {
        metric.visible = checkbox.checked;
        postToHost({ type: "sensorVisibility", id: metric.id, visible: metric.visible });
        renderCards();
        renderCatalog();
      });
      const text = document.createElement("div");
      text.style.minWidth = "0";
      const name = document.createElement("div");
      name.className = "catalog-item-name";
      name.textContent = metric.name;
      const meta = document.createElement("div");
      meta.className = "catalog-item-meta";
      meta.textContent = [metric.hardwareName, metric.category, metric.unit].filter(Boolean).join(" · ");
      text.append(name, meta);
      label.append(checkbox, text);
      catalogList.append(label);
    }
    const visibleCount = allMetrics.filter(isVisible).length;
    catalogCount.textContent = "Обнаружено: " + allMetrics.length + " · На ленте: " + visibleCount;
  }

  function applyAppearanceSettings(settings) {
    if (!settings || settingsApplied) return;
    settingsApplied = true;
    const panel = document.getElementById("panelOpacity");
    const card = document.getElementById("cardOpacity");
    const gap = document.getElementById("cardGap");
    panel.value = settings.panelOpacity ?? "82";
    card.value = settings.cardOpacity ?? "62";
    gap.value = settings.spacing ?? "7";
    root.style.setProperty("--panel-alpha", (Number(panel.value) / 100).toFixed(2));
    root.style.setProperty("--card-alpha", (Number(card.value) / 100).toFixed(2));
    root.style.setProperty("--card-gap", Number(gap.value) + "px");
  }

  function bindRange(id, variable, key, scale) {
    const control = document.getElementById(id);
    control.addEventListener("input", () => {
      const value = Number(control.value);
      root.style.setProperty(variable, scale(value));
      postToHost({ type: "appearanceSetting", key, value: String(value) });
    });
  }

  function setActiveTab(tabName) {
    document.querySelectorAll(".settings-tab").forEach(button => {
      button.classList.toggle("active", button.dataset.tab === tabName);
    });
    document.getElementById("appearancePage").hidden = tabName !== "appearance";
    document.getElementById("sensorsPage").hidden = tabName !== "sensors";
    catalogVisible = tabName === "sensors";
    if (catalogVisible) renderCatalog();
  }

  document.getElementById("settingsButton").addEventListener("click", () => {
    settingsPanel.hidden = !settingsPanel.hidden;
    if (!settingsPanel.hidden && catalogVisible) renderCatalog();
  });
  document.querySelectorAll(".settings-tab").forEach(button => {
    button.addEventListener("click", () => setActiveTab(button.dataset.tab));
  });
  catalogSearch.addEventListener("input", renderCatalog);
  catalogCategory.addEventListener("change", renderCatalog);

  bindRange("panelOpacity", "--panel-alpha", "appearance.panelOpacity", value => (value / 100).toFixed(2));
  bindRange("cardOpacity", "--card-alpha", "appearance.cardOpacity", value => (value / 100).toFixed(2));
  bindRange("cardGap", "--card-gap", "layout.spacing", value => value + "px");

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener("message", event => {
      const message = event.data;
      if (message.type === "telemetry") {
        const previousSignature = catalogSignature;
        allMetrics = Array.isArray(message.metrics) ? message.metrics : [];
        metricsById = new Map(allMetrics.map(metric => [metric.id, metric]));
        catalogSignature = allMetrics.map(metric => metric.id + ":" + metric.visible + ":" + metric.name).join("|");
        applyAppearanceSettings(message.settings);
        if (catalogSignature !== previousSignature) {
          renderCategoryOptions();
          renderCards();
          if (catalogVisible) renderCatalog();
        } else {
          for (const metric of allMetrics) updateMetric(metric);
        }
        const active = allMetrics.filter(metric => metric.available && metric.visible).length;
        statusText.textContent = (message.providerStatus || "Мониторинг активен") +
          " · показаний: " + active + "/" + allMetrics.filter(isVisible).length;
        footer.classList.remove("error");
      } else if (message.type === "telemetry-error" || message.type === "settings-error") {
        statusText.textContent = message.message || "Ошибка телеметрии";
        footer.classList.add("error");
      }
    });
  } else {
    statusText.textContent = "Откройте этот интерфейс через WebView2";
  }
})();
