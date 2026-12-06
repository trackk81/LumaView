(function () {
  var saved = "";
  try { saved = localStorage.getItem("dollview_lang") || ""; } catch (e) {}
  var lang = saved === "ko" || saved === "en"
    ? saved
    : ((navigator.language || "ko").toLowerCase().indexOf("ko") === 0 ? "ko" : "en");
  var btn = document.getElementById("langBtn");

  function applyLang() {
    document.documentElement.lang = lang;
    if (btn) btn.textContent = lang === "ko" ? "English" : "한국어";
    var nodes = document.querySelectorAll("[data-ko]");
    for (var i = 0; i < nodes.length; i++) {
      nodes[i].textContent = nodes[i].getAttribute(lang === "ko" ? "data-ko" : "data-en");
    }
    var blocks = document.querySelectorAll("[data-lang-block]");
    for (var j = 0; j < blocks.length; j++) {
      blocks[j].style.display = blocks[j].getAttribute("data-lang-block") === lang ? "" : "none";
    }
  }

  if (btn) {
    btn.addEventListener("click", function () {
      lang = lang === "ko" ? "en" : "ko";
      try { localStorage.setItem("dollview_lang", lang); } catch (e) {}
      applyLang();
    });
  }
  applyLang();

  // Auto-sync version badge and latest release download links from GitHub API.
  fetch("https://api.github.com/repos/trackk81/LumaView/releases/latest")
    .then(function (r) { return r.ok ? r.json() : null; })
    .then(function (rel) {
      if (!rel || !rel.tag_name) return;
      var badge = document.getElementById("verBadge");
      if (badge) badge.textContent = rel.tag_name;
      var dlSetup = document.getElementById("dlSetup");
      var dlZip = document.getElementById("dlZip");
      var assets = rel.assets || [];
      for (var i = 0; i < assets.length; i++) {
        var a = assets[i];
        if (dlSetup && /^DollView-Setup-.*-x64\.exe$/i.test(a.name)) dlSetup.href = a.browser_download_url;
        if (dlZip && /^DollView-.*-win-x64\.zip$/i.test(a.name)) dlZip.href = a.browser_download_url;
      }
    })
    .catch(function () {});
})();
