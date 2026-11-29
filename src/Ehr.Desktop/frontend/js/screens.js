// A view's own screens (views.js): a screen it opens over the one shown, such as an account's desktop sign-ins over
// the staff list, with a way back to where the person was. Imports only dom.js.
//
// In index.html, the view's section holds each screen as `<div data-screen="…">`, the first named "main" and shown,
// the others hidden; each screen has an `<h1 tabindex="-1">`, in the HTML or drawn by its module. The view's module
// makes `screens(section, returned)` once, then:
//   open(name, draw)  draws the screen named, with `await draw(element)`, and shows it in place of the one shown, the
//                     focus on its h1. The screen it covered is kept as it was, filters, what was typed and all.
//   back()            shows the screen covered again, scrolled where it was, the focus on its h1, then calls
//                     `returned(name)` so the view can bring it up to date where it stands (a list reloaded, its filters
//                     kept).
//   main()            shows the main screen, forgetting the ways back: when the view is chosen in the app bar.
//   backLink(words)   the way back for a screen's head (docs/brand: sc-back), "Back to …" in the words of the screen
//                     it returns to.

import { el } from './dom.js';

export function screens(section, returned = () => {}) {
  // The screens covered, the latest last, each with where the page was scrolled.
  const covered = [];
  const screen = (name) => section.querySelector(`:scope > [data-screen="${name}"]`);
  let shown = 'main';
  // Moves on with each change of screen, so a screen drawn too late, after the person went elsewhere, isn't shown.
  let moves = 0;

  function show(name, focus) {
    for (const each of section.querySelectorAll(':scope > [data-screen]')) each.hidden = each.dataset.screen !== name;
    shown = name;
    if (focus) screen(name).querySelector('h1')?.focus();
  }

  const api = {
    get shown() {
      return shown;
    },
    async open(name, draw) {
      const move = ++moves;
      const from = { name: shown, scroll: window.scrollY };
      await draw(screen(name));
      if (move !== moves) return;
      covered.push(from);
      show(name, true);
      window.scrollTo(0, 0);
    },
    back() {
      moves += 1;
      const to = covered.pop() ?? { name: 'main', scroll: 0 };
      show(to.name, true);
      window.scrollTo(0, to.scroll);
      returned(to.name);
    },
    main() {
      moves += 1;
      covered.length = 0;
      show('main', false);
    },
    backLink(words) {
      const link = el('a', { className: 'sc-back', href: '#', textContent: words });
      link.addEventListener('click', (event) => {
        event.preventDefault();
        api.back();
      });
      return el('div', { className: 'sc-pagehead' }, el('p', {}, link));
    },
  };
  return api;
}
