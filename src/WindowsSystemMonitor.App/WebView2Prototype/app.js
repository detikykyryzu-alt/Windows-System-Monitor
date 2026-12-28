(() => {
  "use strict";

  const root = document.documentElement;
  const widget = document.getElementById("widget");
  const metricsRoot = document.getElementById("metrics");
  const statusText = document.getElementById("statusText");
  const footer = document.querySelector(".footer");
  const settingsPanel = document.getElementById("settingsPanel");
  const catalogList = document.getElementById("catalogList");
  const catalogCount = document.getElementById("catalogCount");
  const catalogSearch = document.getElementById("catalogSearch");
  const catalogCategory = document.getElementById("catalogCategory");
  const history = new Map();
  const lastRecorded = new Map();
  const cards = new Map();
  const settingTimers = new Map();
  const displaySettings = {
    cardFormat: "Авто",
    temperatureUnits: "Авто",
    showUnavailable: true,
    historyPeriodSeconds: 60,
    graphIntervalMs: 1000,
    theme: "Тёмная",
    accent: "Сине-фиолетовый",
    material: "Полупрозрачный",
    radius: 10,
    border: 45,
    font: "Средний",
    icons: "Средний",
    animations: true,
    showIcon: true,
    showTitle: true,
    showUnit: true,
    showGraph: true,
    density: "Обычная",
    thresholdsEnabled: false,
    showThresholds: false
  };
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
  let lastSettingsSignature = "";
  let catalogVisible = false;
  let displayOptionsSignature = "";

  function postToHost(message) {
    if (window.chrome && window.chrome.webview)
      window.chrome.webview.postMessage(message);
  }

  let lastPersistedOrder = "";

  function loadOrder() {
    return [];
  }

  function saveOrder() {
    const serialized = JSON.stringify(orderedIds);
    if (serialized === lastPersistedOrder) return;
    lastPersistedOrder = serialized;
    postToHost({ type: "appearanceSetting", key: "layout.cardOrder", value: serialized });
  }

  function isVisible(metric) {
    return metric.visible === true;
  }

  function isCardDisplayed(metric) {
    return isVisible(metric) && (displaySettings.showUnavailable || metric.available);
  }

  function normalizeOrder() {
    const knownIds = allMetrics.map(metric => metric.id);
    for (const id of knownIds) {
      if (!orderedIds.includes(id)) orderedIds.push(id);
    }
    saveOrder();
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
    if (metric.category === "Процессор") return "var(--accent)";
    if (metric.category === "Видеокарта") return "var(--accent-violet)";
    return defaultAccents[metric.category] || "#9baed0";
  }

  function applyVisualSettings() {
    const palettes = {
      "Сине-фиолетовый": ["#8faeff", "#b09bff"],
      "Синий": ["#65aaff", "#82c5ff"],
      "Фиолетовый": ["#a28aff", "#c09cff"],
      "Зелёный": ["#68cfa9", "#91e0bf"],
      "Пользовательский": ["#8faeff", "#b09bff"]
    };
    const palette = palettes[displaySettings.accent] || palettes["Сине-фиолетовый"];
    root.style.setProperty("--accent", palette[0]);
    root.style.setProperty("--accent-violet", palette[1]);
    root.style.setProperty("--card-radius", displaySettings.radius + "px");
    root.style.setProperty("--panel-radius", (displaySettings.radius + 2) + "px");
    root.style.setProperty("--border-alpha", (displaySettings.border / 100).toFixed(2));
    root.style.setProperty("--font-scale", displaySettings.font === "Маленький" ? ".9" : displaySettings.font === "Большой" ? "1.12" : "1");
    root.style.setProperty("--icon-scale", displaySettings.icons === "Маленький" ? ".82" : displaySettings.icons === "Большой" ? "1.2" : "1");
    root.style.setProperty("--motion-duration", displaySettings.animations ? ".16s" : "0s");
    widget.dataset.density = displaySettings.density;

    let blur = "28px";
    let alpha = ".84";
    if (displaySettings.material === "Сплошной") {
      blur = "0px";
      alpha = ".98";
    } else if (displaySettings.material === "Системный эффект") {
      blur = "38px";
      alpha = ".72";
    }
    root.style.setProperty("--blur-size", blur);

    const light = displaySettings.theme === "Светлая" ||
      (displaySettings.theme === "Системная" && window.matchMedia &&
       window.matchMedia("(prefers-color-scheme: light)").matches);
    const backgroundRgb = light ? "245, 248, 255" : "12, 18, 32";
    const panelOpacity = Number(document.getElementById("panelOpacity")?.value ?? 92) / 100;
    const effectiveAlpha = Math.max(0.05, Math.min(1, Number(alpha) * panelOpacity));
    root.style.setProperty("--panel-background", "rgba(" + backgroundRgb + ", " + effectiveAlpha.toFixed(3) + ")");
    widget.dataset.theme = light ? "light" : "dark";
  }

  function temperatureDisplay(metric) {
    const raw = Number(String(metric.value).replace(",", "."));
    if (!Number.isFinite(raw) || metric.unit !== "°C")
      return { value: metric.value, unit: metric.unit || "" };
    if (displaySettings.temperatureUnits === "Фаренгейт")
      return { value: (raw * 9 / 5 + 32).toFixed(1), unit: "°F" };
    if (displaySettings.temperatureUnits === "Кельвин")
      return { value: (raw + 273.15).toFixed(1), unit: "K" };
    return { value: metric.value, unit: "°C" };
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

    icon.hidden = !displaySettings.showIcon;
    name.hidden = !displaySettings.showTitle;
    unit.hidden = !displaySettings.showUnit;
    chart.hidden = !displaySettings.showGraph;
    card.classList.toggle("no-icon", !displaySettings.showIcon);
    card.classList.toggle("no-chart", !displaySettings.showGraph);
    card.append(icon, info, chart);
    card.addEventListener("dragstart", onDragStart);
    card.addEventListener("dragover", onDragOver);
    card.addEventListener("dragleave", () => card.classList.remove("drag-over"));
    card.addEventListener("drop", onDrop);
    card.addEventListener("dragend", onDragEnd);
    cards.set(metric.id, { card, value, unit, state, line, glow });
    applyCardFormat(card);
    return card;
  }

  function applyCardFormat(card) {
    card.classList.toggle("format-number", displaySettings.cardFormat === "Число");
    card.classList.toggle("format-graph", displaySettings.cardFormat === "График");
  }

  function drawChart(id, target) {
    const now = Date.now();
    const cutoff = now - displaySettings.historyPeriodSeconds * 1000;
    const points = (history.get(id) || []).filter(point => point.time >= cutoff);
    history.set(id, points);
    if (points.length < 2) {
      target.line.setAttribute("points", "");
      target.glow.setAttribute("points", "");
      return;
    }
    const values = points.map(point => point.value);
    const min = Math.min(...values);
    const max = Math.max(...values);
    const range = Math.max(max - min, 0.001);
    const coords = values.map((point, index) => {
      const x = index * 100 / (values.length - 1);
      const y = 24 - ((point - min) / range) * 19;
      return x.toFixed(1) + "," + y.toFixed(1);
    }).join(" ");
    target.line.setAttribute("points", coords);
    target.glow.setAttribute("points", coords);
  }

  function updateMetric(metric) {
    const target = cards.get(metric.id);
    if (!target) return;
    const display = metric.available ? temperatureDisplay(metric) : { value: "—", unit: metric.unit || "" };
    target.value.textContent = display.value;
    target.unit.textContent = display.unit;
    const numericValue = metric.available ? Number(String(metric.value).replace(",", ".")) : Number.NaN;
    const lowThreshold = metric.thresholdLow === "" || metric.thresholdLow == null
      ? Number.NaN : Number(metric.thresholdLow);
    const highThreshold = metric.thresholdHigh === "" || metric.thresholdHigh == null
      ? Number.NaN : Number(metric.thresholdHigh);
    const belowThreshold = displaySettings.thresholdsEnabled && displaySettings.showThresholds &&
      Number.isFinite(numericValue) && Number.isFinite(lowThreshold) && numericValue < lowThreshold;
    const aboveThreshold = displaySettings.thresholdsEnabled && displaySettings.showThresholds &&
      Number.isFinite(numericValue) && Number.isFinite(highThreshold) && numericValue > highThreshold;
    const thresholdWarning = belowThreshold
      ? "⚠ Ниже " + lowThreshold + (metric.unit ? " " + metric.unit : "")
      : aboveThreshold
        ? "⚠ Выше " + highThreshold + (metric.unit ? " " + metric.unit : "")
        : "";
    target.state.textContent = thresholdWarning || metric.state ||
      (metric.available ? "Датчик доступен" : "Нет актуального показания");
    target.card.title = metric.available && metric.sampledAt
      ? "Последнее показание: " + new Date(metric.sampledAt).toLocaleString()
      : (metric.state || "Нет актуального показания");
    target.card.classList.toggle("unavailable", !metric.available);
    target.card.classList.toggle("threshold-alert", belowThreshold || aboveThreshold);
    applyCardFormat(target.card);

    if (metric.available) {
      const numeric = numericValue;
      if (Number.isFinite(numeric)) {
        const now = Date.now();
        const last = lastRecorded.get(metric.id) || 0;
        if (now - last >= displaySettings.graphIntervalMs) {
          const points = history.get(metric.id) || [];
          points.push({ time: now, value: numeric });
          const cutoff = now - displaySettings.historyPeriodSeconds * 1000;
          while (points.length && points[0].time < cutoff) points.shift();
          const maxPoints = Math.min(1800, Math.max(2,
            Math.ceil(displaySettings.historyPeriodSeconds * 1000 / displaySettings.graphIntervalMs)));
          if (points.length > maxPoints) points.splice(0, points.length - maxPoints);
          history.set(metric.id, points);
          lastRecorded.set(metric.id, now);
        }
        drawChart(metric.id, target);
      }
    }
  }

  function renderCards() {
    normalizeOrder();
    cards.clear();
    metricsRoot.replaceChildren();
    for (const id of orderedIds) {
      const metric = metricsById.get(id);
      if (!metric || !isCardDisplayed(metric)) continue;
      metricsRoot.append(createCard(metric));
    }
    for (const metric of allMetrics) {
      if (isCardDisplayed(metric)) updateMetric(metric);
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
      const label = document.createElement("div");
      label.className = "catalog-item";
      const checkbox = document.createElement("input");
      checkbox.type = "checkbox";
      checkbox.checked = isVisible(metric);
      checkbox.setAttribute("aria-label", "Показывать " + metric.name);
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
      const thresholdDetails = document.createElement("details");
      thresholdDetails.className = "catalog-threshold";
      const thresholdSummary = document.createElement("summary");
      thresholdSummary.textContent = "Пороги" + (metric.unit ? " · " + metric.unit : "");
      const thresholdEditor = document.createElement("div");
      thresholdEditor.className = "catalog-threshold-editor";
      const lowInput = document.createElement("input");
      lowInput.type = "number";
      lowInput.step = "any";
      lowInput.placeholder = "Мин.";
      lowInput.setAttribute("aria-label", "Нижний порог");
      lowInput.value = metric.thresholdLow || "";
      const highInput = document.createElement("input");
      highInput.type = "number";
      highInput.step = "any";
      highInput.placeholder = "Макс.";
      highInput.setAttribute("aria-label", "Верхний порог");
      highInput.value = metric.thresholdHigh || "";
      const saveThreshold = document.createElement("button");
      saveThreshold.type = "button";
      saveThreshold.textContent = "Сохранить";
      saveThreshold.addEventListener("click", () => {
        postToHost({
          type: "sensorThreshold",
          id: metric.id,
          low: lowInput.value.trim(),
          high: highInput.value.trim()
        });
      });
      thresholdEditor.append(lowInput, highInput, saveThreshold);
      thresholdDetails.append(thresholdSummary, thresholdEditor);
      label.append(checkbox, text, thresholdDetails);
      catalogList.append(label);
    }
    const visibleCount = allMetrics.filter(isVisible).length;
    catalogCount.textContent = "Обнаружено: " + allMetrics.length + " · Выбрано: " + visibleCount;
  }

  function applyAppearanceSettings(settings) {
    if (!settings) return;
    const signature = JSON.stringify(settings);
    if (signature === lastSettingsSignature) return;
    lastSettingsSignature = signature;
    const panel = document.getElementById("panelOpacity");
    const card = document.getElementById("cardOpacity");
    const gap = document.getElementById("cardGap");
    panel.value = settings.panelOpacity ?? "92";
    card.value = settings.cardOpacity ?? "100";
    gap.value = settings.spacing ?? "8";
    root.style.setProperty("--panel-opacity", (Number(panel.value) / 100).toFixed(2));
    root.style.setProperty("--cards-opacity", (Number(card.value) / 100).toFixed(2));
    root.style.setProperty("--card-gap", Number(gap.value) + "px");

    if (typeof settings.cardOrder === "string") {
      try {
        const parsedOrder = JSON.parse(settings.cardOrder);
        if (Array.isArray(parsedOrder) && parsedOrder.every(id => typeof id === "string")) {
          orderedIds = [...new Set(parsedOrder)];
          lastPersistedOrder = JSON.stringify(orderedIds);
        }
      } catch (_) {
        orderedIds = [];
        lastPersistedOrder = "";
      }
    }

    displaySettings.cardFormat = settings.cardFormat || "Авто";
    displaySettings.temperatureUnits = settings.temperatureUnits || "Авто";
    displaySettings.showUnavailable = settings.showUnavailable !== false;
    displaySettings.historyPeriodSeconds = Number(settings.historyPeriodSeconds) || 60;
    displaySettings.graphIntervalMs = Number(settings.graphIntervalMs) || 1000;
    displaySettings.theme = settings.theme || "Тёмная";
    displaySettings.accent = settings.accent || "Сине-фиолетовый";
    displaySettings.material = settings.material || "Полупрозрачный";
    displaySettings.radius = Number(settings.radius ?? 10);
    displaySettings.border = Number(settings.border ?? 45);
    displaySettings.font = settings.font || "Средний";
    displaySettings.icons = settings.icons || "Средний";
    displaySettings.animations = String(settings.animations).toLowerCase() !== "false";
    displaySettings.showIcon = settings.cardsIcon !== false;
    displaySettings.showTitle = settings.cardsTitle !== false;
    displaySettings.showUnit = settings.cardsUnit !== false;
    displaySettings.showGraph = settings.cardsGraph !== false;
    displaySettings.density = settings.cardsDensity || "Обычная";
    displaySettings.thresholdsEnabled = settings.sensorsThresholdsEnabled === true;
    displaySettings.showThresholds = settings.cardsThresholdEnabled === true;
    catalogSearch.hidden = settings.sensorSearch === false;
    catalogCategory.hidden = settings.sensorCategories === false;
    document.getElementById("theme").value = displaySettings.theme;
    document.getElementById("accent").value = displaySettings.accent;
    document.getElementById("material").value = displaySettings.material;
    document.getElementById("radius").value = displaySettings.radius;
    document.getElementById("border").value = displaySettings.border;
    document.getElementById("font").value = displaySettings.font;
    document.getElementById("icons").value = displaySettings.icons;
    document.getElementById("animations").checked = displaySettings.animations;
    applyVisualSettings();
    document.getElementById("cardFormat").value = displaySettings.cardFormat;
    document.getElementById("historyPeriod").value = settings.cardsPeriod || "60 секунд";
    document.getElementById("graphInterval").value = settings.graphInterval || "1 секунда";
    document.getElementById("temperatureUnits").value = displaySettings.temperatureUnits;
    document.getElementById("showUnavailable").checked = displaySettings.showUnavailable;
    document.getElementById("layoutSide").value = settings.layoutSide || "Справа";
    document.getElementById("displayDetect").checked = settings.displayDetect !== false;
    document.getElementById("layoutOffset").value = settings.layoutOffset ?? "18";
    document.getElementById("topmost").checked = settings.topmost === true;
    document.getElementById("layoutFree").checked = settings.layoutFree !== false;
    document.getElementById("layoutLock").checked = settings.layoutLock === true;
    document.getElementById("layoutResize").checked = settings.layoutResize !== false;
    document.getElementById("hideFullscreen").checked = settings.hideFullscreen !== false;
    document.getElementById("pauseFullscreen").checked = settings.pauseFullscreen === true;
    document.getElementById("slowGames").checked = settings.slowGames !== false;
  }

  function updateDisplayControls(displays, settings) {
    const select = document.getElementById("displayTarget");
    const items = Array.isArray(displays) ? displays : [];
    const signature = items.map(display =>
      [display.deviceName, display.label, display.primary, display.current].join(":")).join("|");
    const previous = select.value;
    if (signature !== displayOptionsSignature) {
      select.replaceChildren();
      for (const display of items) {
        const option = document.createElement("option");
        option.value = display.deviceName;
        option.textContent = display.label;
        select.appendChild(option);
      }
      displayOptionsSignature = signature;
    }
    if (items.length === 0) {
      const option = document.createElement("option");
      option.value = "";
      option.textContent = "Мониторы не обнаружены";
      select.appendChild(option);
      select.disabled = true;
      return;
    }
    select.disabled = false;
    const target = settings?.displayTarget || "Основной";
    const selected = target === "Основной"
      ? items.find(display => display.primary)
      : target === "Текущий"
        ? items.find(display => display.current)
        : items.find(display => display.deviceName === target);
    select.value = selected?.deviceName || items.find(display => display.primary)?.deviceName || items[0].deviceName;
    if (!selected && previous && items.some(display => display.deviceName === previous))
      select.value = previous;
  }

  function persistRangeSetting(key, value, immediate = false) {
    if (settingTimers.has(key)) {
      clearTimeout(settingTimers.get(key));
      settingTimers.delete(key);
    }
    if (immediate) {
      postToHost({ type: "appearanceSetting", key, value: String(value) });
      return;
    }
    const timer = setTimeout(() => {
      settingTimers.delete(key);
      postToHost({ type: "appearanceSetting", key, value: String(value) });
    }, 180);
    settingTimers.set(key, timer);
  }

  function bindRange(id, variable, key, scale) {
    const control = document.getElementById(id);
    const apply = immediate => {
      const value = Number(control.value);
      root.style.setProperty(variable, scale(value));
      persistRangeSetting(key, value, immediate);
    };
    control.addEventListener("input", () => {
      apply(false);
      if (id === "panelOpacity") applyVisualSettings();
    });
    control.addEventListener("change", () => {
      apply(true);
      if (id === "panelOpacity") applyVisualSettings();
    });
  }

  function setActiveTab(tabName) {
    document.querySelectorAll(".settings-tab").forEach(button => {
      button.classList.toggle("active", button.dataset.tab === tabName);
    });
    document.getElementById("appearancePage").hidden = tabName !== "appearance";
    document.getElementById("sensorsPage").hidden = tabName !== "sensors";
    document.getElementById("placementPage").hidden = tabName !== "placement";
    catalogVisible = tabName === "sensors";
    if (catalogVisible) renderCatalog();
  }

  document.getElementById("openSettingsHub").addEventListener("click", () => {
    postToHost({ type: "openSettingsHub" });
  });
  document.getElementById("settingsButton").addEventListener("click", () => {
    settingsPanel.hidden = !settingsPanel.hidden;
    if (!settingsPanel.hidden && catalogVisible) renderCatalog();
  });
  document.querySelectorAll(".settings-tab").forEach(button => {
    button.addEventListener("click", () => setActiveTab(button.dataset.tab));
  });
  catalogSearch.addEventListener("input", renderCatalog);
  catalogCategory.addEventListener("change", renderCatalog);

  document.getElementById("displayTarget").addEventListener("change", event => {
    if (event.target.value)
      postToHost({ type: "appearanceSetting", key: "display.target", value: event.target.value });
  });
  document.getElementById("displayDetect").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "display.detect", value: String(event.target.checked) });
  });
  document.getElementById("layoutSide").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "layout.side", value: event.target.value });
  });
  bindRange("layoutOffset", "--layout-offset", "layout.offset", value => value + "px");
  document.getElementById("topmost").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "behavior.topmost", value: String(event.target.checked) });
  });
  document.getElementById("layoutFree").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "layout.free", value: String(event.target.checked) });
  });
  document.getElementById("layoutLock").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "layout.lock", value: String(event.target.checked) });
  });
  document.getElementById("layoutResize").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "layout.resize", value: String(event.target.checked) });
  });
  document.getElementById("hideFullscreen").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "behavior.fullscreen", value: String(event.target.checked) });
  });
  document.getElementById("pauseFullscreen").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "behavior.pause", value: String(event.target.checked) });
  });
  document.getElementById("slowGames").addEventListener("change", event => {
    postToHost({ type: "appearanceSetting", key: "behavior.games", value: String(event.target.checked) });
  });

  bindRange("panelOpacity", "--panel-opacity", "appearance.panelOpacity", value => (value / 100).toFixed(2));
  bindRange("cardOpacity", "--cards-opacity", "appearance.cardOpacity", value => (value / 100).toFixed(2));
  bindRange("cardGap", "--card-gap", "layout.spacing", value => value + "px");

  document.getElementById("theme").addEventListener("change", event => {
    displaySettings.theme = event.target.value;
    applyVisualSettings();
    postToHost({ type: "appearanceSetting", key: "appearance.theme", value: event.target.value });
  });
  document.getElementById("accent").addEventListener("change", event => {
    displaySettings.accent = event.target.value;
    applyVisualSettings();
    for (const metric of allMetrics) {
      const target = cards.get(metric.id);
      if (target) target.card.style.setProperty("--metric-accent", accentFor(metric));
    }
    postToHost({ type: "appearanceSetting", key: "appearance.accent", value: event.target.value });
  });
  document.getElementById("material").addEventListener("change", event => {
    displaySettings.material = event.target.value;
    applyVisualSettings();
    postToHost({ type: "appearanceSetting", key: "appearance.material", value: event.target.value });
  });
  const radiusControl = document.getElementById("radius");
  radiusControl.addEventListener("input", event => {
    displaySettings.radius = Number(event.target.value);
    applyVisualSettings();
    persistRangeSetting("appearance.radius", event.target.value, false);
  });
  const borderControl = document.getElementById("border");
  borderControl.addEventListener("input", event => {
    displaySettings.border = Number(event.target.value);
    applyVisualSettings();
    persistRangeSetting("appearance.border", event.target.value, false);
  });
  radiusControl.addEventListener("change", event => persistRangeSetting("appearance.radius", event.target.value, true));
  borderControl.addEventListener("change", event => persistRangeSetting("appearance.border", event.target.value, true));
  document.getElementById("font").addEventListener("change", event => {
    displaySettings.font = event.target.value;
    applyVisualSettings();
    postToHost({ type: "appearanceSetting", key: "appearance.font", value: event.target.value });
  });
  document.getElementById("icons").addEventListener("change", event => {
    displaySettings.icons = event.target.value;
    applyVisualSettings();
    postToHost({ type: "appearanceSetting", key: "appearance.icons", value: event.target.value });
  });
  document.getElementById("animations").addEventListener("change", event => {
    displaySettings.animations = event.target.checked;
    applyVisualSettings();
    postToHost({ type: "appearanceSetting", key: "appearance.animations", value: String(event.target.checked) });
  });

  document.getElementById("cardFormat").addEventListener("change", event => {
    displaySettings.cardFormat = event.target.value;
    postToHost({ type: "appearanceSetting", key: "cards.format", value: event.target.value });
    for (const { card } of cards.values()) applyCardFormat(card);
  });
  document.getElementById("historyPeriod").addEventListener("change", event => {
    const periods = { "30 секунд": 30, "60 секунд": 60, "5 минут": 300, "15 минут": 900 };
    displaySettings.historyPeriodSeconds = periods[event.target.value] || 60;
    for (const [id, target] of cards) drawChart(id, target);
    postToHost({ type: "appearanceSetting", key: "cards.period", value: event.target.value });
  });
  document.getElementById("graphInterval").addEventListener("change", event => {
    const intervals = { "500 мс": 500, "1 секунда": 1000, "2 секунды": 2000, "5 секунд": 5000 };
    displaySettings.graphIntervalMs = intervals[event.target.value] || 1000;
    postToHost({ type: "appearanceSetting", key: "performance.graph", value: event.target.value });
  });

  document.getElementById("temperatureUnits").addEventListener("change", event => {
    displaySettings.temperatureUnits = event.target.value;
    postToHost({ type: "appearanceSetting", key: "sensors.units", value: event.target.value });
    for (const metric of allMetrics) updateMetric(metric);
  });
  document.getElementById("showUnavailable").addEventListener("change", event => {
    displaySettings.showUnavailable = event.target.checked;
    postToHost({ type: "appearanceSetting", key: "sensors.unavailable", value: String(event.target.checked) });
    renderCards();
  });

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener("message", event => {
      const message = event.data;
      if (message.type === "telemetry") {
        const previousSignature = catalogSignature;
        const previousSettingsSignature = lastSettingsSignature;
        allMetrics = Array.isArray(message.metrics) ? message.metrics : [];
        metricsById = new Map(allMetrics.map(metric => [metric.id, metric]));
        catalogSignature = allMetrics.map(metric =>
          [metric.id, metric.visible, metric.name, metric.available,
            metric.thresholdLow, metric.thresholdHigh].join(":")).join("|");
        applyAppearanceSettings(message.settings);
        updateDisplayControls(message.displays, message.settings);
        if (catalogSignature !== previousSignature || lastSettingsSignature !== previousSettingsSignature) {
          renderCategoryOptions();
          renderCards();
          if (catalogVisible) renderCatalog();
        } else {
          for (const metric of allMetrics) {
            if (isCardDisplayed(metric)) updateMetric(metric);
          }
        }
        const active = allMetrics.filter(metric => metric.available && isCardDisplayed(metric)).length;
        const shown = allMetrics.filter(isCardDisplayed).length;
        statusText.textContent = (message.providerStatus || "Мониторинг активен") +
          " · показаний: " + active + "/" + shown;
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
