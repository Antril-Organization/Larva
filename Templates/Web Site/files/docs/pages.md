---
title: Pages
order: 2
---

# Pages

Each page is a component in `views/`. The server draws it once and sends plain HTML: no script runs in the browser.

What `{...}` writes is escaped. Only `@html` writes HTML as it is: give it what the site made, never what a visitor wrote.
