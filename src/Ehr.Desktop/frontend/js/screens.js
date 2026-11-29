// A view's own screens (views.js): screens opened over the one shown, each with a way back. In index.html each is a
// `<div data-screen="…">` in the view's section, the first "main", each with an `<h1 tabindex="-1">`.
// `screens(section, returned)`, then:
//   open(name, draw)  `await draw(element)`, then shows it over the one shown, the focus on its h1. The screen covered
//                     is kept as it was.
//   back()            shows the screen covered again, scrolled where it was, the focus on its h1, then `returned(name)`
//                     so the view can bring it up to date.
//   main()            shows the main screen, forgetting the ways back.
//   backLink(words)   the way back, for a screen's head.

import { backLink, pageHead } from './dom.js';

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
      return pageHead(backLink(words, () => api.back()));
    },
  };
  return api;
}
