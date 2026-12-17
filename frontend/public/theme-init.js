// Sets the theme before the first paint, so that a dark page does not flash white. Keep in step with src/shared/theme/theme.ts
// (the same key and values). A file of its own, not inline: the page's policy allows scripts from the site only.
(function () {
  try {
    var saved = localStorage.getItem('vinette-theme');
    var dark =
      saved === 'dark' ||
      (saved !== 'light' && window.matchMedia('(prefers-color-scheme: dark)').matches);
    if (dark) document.documentElement.setAttribute('data-theme', 'dark');
  } catch (e) {
    // no storage or no matchMedia: the light theme
  }
})();
