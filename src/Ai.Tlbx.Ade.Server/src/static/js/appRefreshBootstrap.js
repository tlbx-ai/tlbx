(function () {
  try {
    if (sessionStorage.getItem('midterm.pendingAppRefresh') === '1') {
      document.documentElement.classList.add('tlbx-app-refreshing');
    }
  } catch {
    // Ignore sessionStorage failures and continue with the normal shell.
  }

  try {
    var savedTheme = localStorage.getItem('mm-theme');
    var validThemes = {
      dark: 'dark',
      dim: 'dark',
      light: 'light',
      solarizedDark: 'dark',
      solarizedLight: 'light',
    };
    if (savedTheme && Object.prototype.hasOwnProperty.call(validThemes, savedTheme)) {
      var scheme = validThemes[savedTheme];
      document.documentElement.dataset.theme = savedTheme;
      document.documentElement.dataset.nativeColorScheme = scheme;
      document.documentElement.style.colorScheme = scheme;
    }
  } catch {
    // Ignore localStorage failures in hardened/private browser contexts.
  }
})();
