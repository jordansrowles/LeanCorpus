const compactNavigation = window.matchMedia("(max-width: 1199.98px)");

function normaliseSearchPunctuation() {
  document.addEventListener("input", event => {
    const input = event.target;
    if (!(input instanceof HTMLInputElement) || input.id !== "search-query" || !input.value.includes(".")) return;

    const caret = input.selectionStart;
    const value = input.value;
    const normalised = value.replaceAll(".", " ");
    input.value = normalised;
    if (caret !== null) {
      const normalisedCaret = value.slice(0, caret).replaceAll(".", " ").length;
      input.setSelectionRange(normalisedCaret, normalisedCaret);
    }
  }, true);
}

function findSiteRoot() {
  const logo = document.querySelector("#autocollapse .navbar-brand");
  if (!logo) return null;
  return new URL(logo.getAttribute("href") || "index.html", window.location.href);
}

function normalisePath(value, siteRoot) {
  const path = decodeURIComponent(new URL(value, siteRoot).pathname);
  if (path === "/") return "/index.html";
  return path.endsWith("/") ? `${path}index.html` : path;
}

function containsCurrentPage(item, currentPath, siteRoot) {
  if (item.href && normalisePath(item.href, siteRoot) === currentPath) return true;
  return Array.isArray(item.items) && item.items.some(child => containsCurrentPage(child, currentPath, siteRoot));
}

function createLink(item, siteRoot, className, currentPath) {
  const link = document.createElement("a");
  link.className = className;
  link.textContent = item.name || "Documentation page";
  if (item.href) {
    link.href = new URL(item.href, siteRoot).href;
    if (normalisePath(item.href, siteRoot) === currentPath) link.setAttribute("aria-current", "page");
  }
  return link;
}

function setSectionExpanded(section, expanded) {
  const toggle = section.querySelector(".lc-menu-section-toggle");
  if (!toggle) return;
  section.classList.toggle("is-expanded", expanded);
  toggle.setAttribute("aria-expanded", String(expanded));
  const action = expanded ? "Hide" : "Show";
  toggle.setAttribute("aria-label", `${action} pages in ${toggle.dataset.sectionName}`);
}

function updateSectionDisclosure(section, isCompact) {
  setSectionExpanded(section, !isCompact);
}

function closeOpenCategories(nav, returnFocus = false) {
  for (const category of nav.querySelectorAll(".lc-menu-category.is-open")) {
    category.classList.remove("is-open");
    const toggle = category.querySelector(":scope > .lc-menu-category-toggle");
    const panel = category.querySelector(":scope > .lc-menu-panel");
    toggle?.setAttribute("aria-expanded", "false");
    if (panel) panel.hidden = true;
    if (returnFocus) toggle?.focus();
  }
}

function buildNavigation(navbar, toc, siteRoot) {
  const categories = Array.isArray(toc.items) ? toc.items : [];
  const currentPath = normalisePath(window.location.href, siteRoot);
  const nav = document.createElement("nav");
  nav.className = "lc-primary-nav";
  nav.setAttribute("aria-label", "Documentation sections");
  const list = document.createElement("ul");
  list.className = "lc-category-list";

  categories.forEach((category, categoryIndex) => {
    if (!Array.isArray(category.items) || category.items.length === 0) return;
    const categoryItem = document.createElement("li");
    categoryItem.className = "lc-menu-category";
    const categoryToggle = document.createElement("button");
    categoryToggle.type = "button";
    categoryToggle.className = "lc-menu-category-toggle";
    categoryToggle.setAttribute("aria-label", category.name);
    categoryToggle.setAttribute("aria-expanded", "false");
    categoryToggle.dataset.active = String(containsCurrentPage(category, currentPath, siteRoot));

    const categoryLabel = document.createElement("span");
    categoryLabel.textContent = category.name;
    const categoryChevron = document.createElement("span");
    categoryChevron.className = "lc-menu-chevron";
    categoryChevron.setAttribute("aria-hidden", "true");
    categoryChevron.textContent = "▾";
    categoryToggle.append(categoryLabel, categoryChevron);

    const panel = document.createElement("div");
    panel.className = "lc-menu-panel";
    panel.id = `lc-menu-panel-${categoryIndex}`;
    panel.hidden = true;
    panel.setAttribute("role", "group");
    panel.setAttribute("aria-label", `${category.name} pages`);
    categoryToggle.setAttribute("aria-controls", panel.id);

    const grid = document.createElement("div");
    grid.className = "lc-menu-grid";
    category.items.forEach((sectionItem, sectionIndex) => {
      const section = document.createElement("section");
      section.className = "lc-menu-section is-expanded";
      section.classList.toggle("is-current", containsCurrentPage(sectionItem, currentPath, siteRoot));
      const heading = document.createElement("div");
      heading.className = "lc-menu-section-heading";
      if (sectionItem.href) {
        heading.append(createLink(sectionItem, siteRoot, "lc-menu-section-link", currentPath));
      } else {
        const label = document.createElement("span");
        label.className = "lc-menu-section-link";
        label.textContent = sectionItem.name || "Section";
        heading.append(label);
      }

      const pages = Array.isArray(sectionItem.items) ? sectionItem.items : [];
      if (pages.length > 0) {
        const sectionToggle = document.createElement("button");
        sectionToggle.type = "button";
        sectionToggle.className = "lc-menu-section-toggle";
        sectionToggle.dataset.sectionName = sectionItem.name || "this section";
        sectionToggle.setAttribute("aria-expanded", "true");
        sectionToggle.setAttribute("aria-controls", `lc-menu-pages-${categoryIndex}-${sectionIndex}`);
        sectionToggle.textContent = "▾";
        heading.append(sectionToggle);

        const pageList = document.createElement("ul");
        pageList.className = "lc-menu-pages";
        pageList.id = `lc-menu-pages-${categoryIndex}-${sectionIndex}`;
        for (const pageItem of pages) {
          const pageRow = document.createElement("li");
          pageRow.append(createLink(pageItem, siteRoot, "lc-menu-page-link", currentPath));
          pageList.append(pageRow);
        }

        sectionToggle.addEventListener("click", () => {
          setSectionExpanded(section, !section.classList.contains("is-expanded"));
        });
        section.append(heading, pageList);
      } else {
        section.append(heading);
      }
      grid.append(section);
    });

    panel.append(grid);
    categoryItem.append(categoryToggle, panel);
    categoryToggle.addEventListener("click", () => {
      const shouldOpen = !categoryItem.classList.contains("is-open");
      closeOpenCategories(nav);
      if (shouldOpen) {
        categoryItem.classList.add("is-open");
        categoryToggle.setAttribute("aria-expanded", "true");
        panel.hidden = false;
      }
    });
    panel.addEventListener("click", event => {
      if (event.target instanceof HTMLAnchorElement) closeOpenCategories(nav);
    });
    list.append(categoryItem);
  });

  nav.append(list);
  navbar.insertBefore(nav, navbar.firstChild);
  for (const section of nav.querySelectorAll(".lc-menu-section")) {
    updateSectionDisclosure(section, compactNavigation.matches);
  }

  compactNavigation.addEventListener("change", event => {
    for (const section of nav.querySelectorAll(".lc-menu-section")) {
      updateSectionDisclosure(section, event.matches);
    }
  });
  document.addEventListener("pointerdown", event => {
    if (event.target instanceof Node && !nav.contains(event.target)) closeOpenCategories(nav);
  });
  document.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    const expandedSection = document.activeElement?.closest(".lc-menu-section.is-expanded");
    const sectionToggle = expandedSection?.querySelector(".lc-menu-section-toggle");
    if (sectionToggle && compactNavigation.matches) {
      setSectionExpanded(expandedSection, false);
      sectionToggle.focus();
      event.preventDefault();
      return;
    }

    const openCategory = nav.querySelector(".lc-menu-category.is-open");
    if (openCategory) {
      closeOpenCategories(nav, true);
      event.preventDefault();
    }
  });
  nav.addEventListener("focusout", () => {
    window.setTimeout(() => {
      if (!nav.contains(document.activeElement)) closeOpenCategories(nav);
    }, 0);
  });

  const nativeLists = navbar.querySelectorAll("ul.navbar-nav");
  for (const nativeList of nativeLists) {
    nativeList.hidden = true;
    nativeList.setAttribute("aria-hidden", "true");
  }

  const nativeObserver = new MutationObserver(() => {
    for (const nativeList of navbar.querySelectorAll("ul.navbar-nav")) {
      nativeList.hidden = true;
      nativeList.setAttribute("aria-hidden", "true");
    }
  });
  nativeObserver.observe(navbar, { childList: true, subtree: true });
  navbar.classList.add("lc-navigation-ready");
}

async function startNavigation() {
  const navbar = document.getElementById("navbar");
  const siteRoot = findSiteRoot();
  if (!navbar || !siteRoot) return;

  try {
    const response = await fetch(new URL("toc.json", siteRoot));
    if (!response.ok) return;
    const toc = await response.json();
    if (Array.isArray(toc.items) && toc.items.length > 0) buildNavigation(navbar, toc, siteRoot);
  } catch {
    // Keep DocFX's native navigation available when the generated TOC cannot be loaded.
  }
}

async function copyExampleText(text) {
  if (window.isSecureContext && navigator.clipboard?.writeText) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Network previews can deny clipboard access; try the selection-based path.
    }
  }

  const previousFocus = document.activeElement;
  const selection = document.getSelection();
  const ranges = selection ? Array.from({ length: selection.rangeCount }, (_, index) => selection.getRangeAt(index).cloneRange()) : [];
  const temporary = document.createElement("textarea");
  temporary.value = text;
  temporary.readOnly = true;
  temporary.tabIndex = -1;
  temporary.style.cssText = "position:fixed;top:0;left:0;opacity:0;pointer-events:none";
  document.body.append(temporary);
  try {
    temporary.focus({ preventScroll: true });
    temporary.select();
    return document.execCommand("copy");
  } catch {
    return false;
  } finally {
    temporary.remove();
    if (selection) {
      selection.removeAllRanges();
      ranges.forEach(range => selection.addRange(range));
    }
    previousFocus?.focus({ preventScroll: true });
  }
}

function startInstallTabs() {
  document.querySelectorAll("[data-install-tabs]").forEach(container => {
    if (container.classList.contains("is-ready")) return;
    const list = container.querySelector(".lc-install-tabs");
    const panels = Array.from(container.querySelectorAll(".lc-install-panel"));
    const tabs = [];
    function activate(index, focus = false) {
      panels.forEach((panel, i) => {
        panel.hidden = i !== index;
        tabs[i].setAttribute("aria-selected", String(i === index));
        tabs[i].tabIndex = i === index ? 0 : -1;
      });
      if (focus) tabs[index].focus();
    }
    panels.forEach((panel, index) => {
      const tab = document.createElement("button");
      tab.type = "button";
      tab.id = `${panel.id}-tab`;
      tab.textContent = panel.dataset.installLabel;
      tab.setAttribute("role", "tab");
      tab.setAttribute("aria-controls", panel.id);
      tab.addEventListener("click", () => activate(index));
      tab.addEventListener("keydown", event => {
        let next;
        if (event.key === "ArrowRight") next = (index + 1) % panels.length;
        if (event.key === "ArrowLeft") next = (index - 1 + panels.length) % panels.length;
        if (event.key === "Home") next = 0;
        if (event.key === "End") next = panels.length - 1;
        if (next === undefined) return;
        event.preventDefault();
        activate(next, true);
      });
      tabs.push(tab);
      list.append(tab);
      panel.setAttribute("role", "tabpanel");
      panel.setAttribute("aria-labelledby", tab.id);
      const pre = panel.querySelector("pre");
      const command = document.createElement("div");
      command.className = "lc-install-command";
      pre.before(command);
      const copy = document.createElement("button");
      copy.type = "button";
      copy.className = "lc-button lc-install-copy";
      copy.textContent = "Copy";
      copy.setAttribute("aria-label", `Copy ${panel.dataset.installLabel} command`);
      const status = document.createElement("span");
      status.className = "lc-install-status";
      status.setAttribute("role", "status");
      copy.addEventListener("click", async () => {
        status.textContent = "";
        status.textContent = await copyExampleText(pre.querySelector("code").textContent.trim()) ? "Copied." : "Could not copy. Select the command and copy it manually.";
      });
      command.append(pre, copy);
      command.after(status);
    });
    activate(0);
    list.hidden = false;
    container.classList.add("is-ready");
  });
}

function startExampleShowcases() {
  document.querySelectorAll("[data-example-showcase]").forEach(showcase => {
    if (showcase.classList.contains("is-ready")) return;
    const navigation = showcase.querySelector(".lc-example-navigation");
    const tabList = showcase.querySelector(".lc-example-tabs");
    const selector = showcase.querySelector("select");
    const panels = Array.from(showcase.querySelectorAll(".lc-example-panel"));
    if (!navigation || !tabList || !selector || !panels.length) return;
    const tabs = [];

    function activate(index, focusTab = false) {
      panels.forEach((panel, panelIndex) => {
        const active = panelIndex === index;
        panel.hidden = !active;
        tabs[panelIndex].setAttribute("aria-selected", String(active));
        tabs[panelIndex].tabIndex = active ? 0 : -1;
      });
      selector.value = panels[index].id;
      selector.setAttribute("aria-controls", panels[index].id);
      if (focusTab) tabs[index].focus();
    }

    panels.forEach((panel, index) => {
      const label = panel.dataset.exampleLabel;
      const tab = document.createElement("button");
      tab.type = "button";
      tab.id = `${panel.id}-tab`;
      tab.className = "lc-example-tab";
      tab.setAttribute("role", "tab");
      tab.setAttribute("aria-controls", panel.id);
      const icon = document.createElement("img");
      icon.src = new URL(`assets/lucide/${panel.dataset.exampleIcon}.svg`, findSiteRoot() || window.location.href).href;
      icon.className = "lc-feature-icon";
      icon.alt = "";
      icon.setAttribute("aria-hidden", "true");
      tab.append(icon, document.createTextNode(label));
      tab.addEventListener("click", () => activate(index));
      tab.addEventListener("keydown", event => {
        let next;
        if (event.key === "ArrowDown") next = (index + 1) % panels.length;
        if (event.key === "ArrowUp") next = (index - 1 + panels.length) % panels.length;
        if (event.key === "Home") next = 0;
        if (event.key === "End") next = panels.length - 1;
        if (next === undefined) return;
        event.preventDefault();
        activate(next, true);
      });
      tabs.push(tab);
      tabList.append(tab);
      selector.add(new Option(label, panel.id));
      panel.setAttribute("role", "tabpanel");
      panel.setAttribute("aria-labelledby", tab.id);
      panel.tabIndex = 0;

      const code = panel.querySelector("pre code");
      if (!code) return;
      const actions = document.createElement("div");
      actions.className = "lc-example-actions";
      const copy = document.createElement("button");
      copy.type = "button";
      copy.className = "lc-button lc-example-copy";
      copy.textContent = "Copy code";
      copy.setAttribute("aria-label", `Copy ${label} example`);
      const status = document.createElement("span");
      status.className = "lc-example-copy-status";
      status.setAttribute("role", "status");
      copy.addEventListener("click", async () => {
        status.textContent = "";
        const copied = await copyExampleText(code.textContent);
        status.textContent = copied ? "Copied." : "Could not copy. Select the code and copy it manually.";
      });
      actions.append(copy, status);
      panel.querySelector("pre").before(actions);
    });

    selector.addEventListener("change", () => activate(panels.findIndex(panel => panel.id === selector.value)));
    function selectLinkedExample() {
      let target;
      try { target = document.getElementById(decodeURIComponent(window.location.hash.slice(1))); } catch { return; }
      const index = panels.findIndex(panel => panel === target || panel.contains(target));
      if (index >= 0) activate(index);
    }
    activate(0);
    selectLinkedExample();
    window.addEventListener("hashchange", selectLinkedExample);
    showcase.classList.add("is-ready");
    navigation.hidden = false;
  });
}

export default {
  iconLinks: [
    {
      icon: "github",
      href: "https://github.com/jordansrowles/LeanCorpus",
      title: "GitHub"
    }
  ],
  start: () => {
    document.querySelectorAll(".contribution a.lc-markdown-link, .contribution a.edit-link").forEach(link => {
      const label = link.textContent.trim();
      link.setAttribute("aria-label", label);
      link.title = label;
    });
    normaliseSearchPunctuation();
    startInstallTabs();
    startExampleShowcases();
    void startNavigation();
  }
};
