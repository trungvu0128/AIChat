---
name: iridescent-mentor-site
description: Apply the Hoc Vibe Coding visual direction to mentorship landing pages or adapt it to an existing chat or product workspace when requested. Use a neutral editorial layout, spectral accents, and restrained motion.
---

# Iridescent mentor site

Use the [Hoc Vibe Coding homepage](https://hocvibecoding.com/) as a design reference. The direction pairs a personal, outcome-led offer with a quiet editorial layout and concentrated iridescent color. Create original copy, graphics, and preview interfaces for the project’s audience and brand.

## For a landing page

- Lead with what the visitor will make or accomplish. Explain who helps, what the engagement involves, and who it serves in one short paragraph. Pair a primary action with a secondary link to examples or plans.
- Follow the hero with short, concrete benefits. Resolve real objections in an FAQ, then demonstrate outcomes with original product previews. Group previews by audience or use case only when each group has useful content.
- When comparing offers, lead with what the buyer walks away with. Use proof, a short engagement roadmap, and a final next step where they support the decision. Select and order sections around the visitor’s primary questions.

## For a chat or product workspace

Keep the product's navigation, task order, and controls. Translate the landing hero into the empty state, with a short two-line heading, a useful action, and one original spectral illustration. Let this introduction disappear once the user has content. Use a readable central column for messages, tables, code, or results. Keep the primary input reachable on narrow and short screens.

Carry the visual language into the populated workspace through neutral surfaces, compact pill actions and fine dividers. Keep hover-only row actions discoverable through keyboard focus and touch. When restyling a working chat, verify a send while streaming, switching conversations, and opening the context panel.

## Build the visual system

- Use near-white surfaces, charcoal type, muted secondary text, and thin neutral dividers. Give text comfortable line lengths and sections generous vertical spacing. Choose a clean sans with strong support for the target language, including Vietnamese diacritics when applicable.
- The reference opens in light mode and offers a dark theme. Use near-white and near-black surfaces as counterparts. Give panes, controls, text, borders, focus indicators and code blocks semantic color tokens. If a switch is included, persist the choice locally and test each theme.
- Concentrate color near the hero artwork, a thin edge, or a preview backdrop. A fading square grid and a spectrum progressing from cobalt through cyan and rose to amber can give a flat surface depth. An original CSS illustration works well in an app empty state. Keep the path behind the headline quiet and test Vietnamese accents at the chosen line height.
- Use a compact sticky header, pill-shaped actions, and an obvious selected state. Let a large, tightly spaced headline and one solid primary button establish hierarchy. Use a restrained outline or soft neutral fill for the secondary action.
- Treat examples as editorial case studies. Pair a concise outcome and description with a browser-framed preview that shows enough realistic product UI to explain what the visitor could build. Stack these pairs on narrow screens and keep meaningful preview details readable.

## Choreograph interaction

The reference homepage showed expandable FAQ rows, selectable categories that replace the examples, a fixed mascot that changes expression and pose, and a scrolling strip with a pause control. Use interactions only where they help visitors explore an offer or find their next step. The values below are suggested implementation defaults.

- Tabs and buttons can transition color in 120–180 ms. Switch the content promptly and, if useful, fade in the new panel over 180–240 ms with slight upward motion. Keep focus on the selected tab and support keyboard navigation.
- Let disclosures expand in place over roughly 180–250 ms. Rotate the chevron and expose the expanded state to assistive technology. Keep collapsed content out of the tab order.
- If the design needs ambient motion, use a slow gradient drift, a small original character with brief reactions, or a pausable marquee. Choose one dominant effect per viewport. Keep any floating control clear of links and content, especially on mobile.
- Under `prefers-reduced-motion: reduce`, present reveals fully visible, make continuous movement static, and keep every control usable. Provide a visible pause control for continuous scrolling and keep duplicate marquee items out of the accessibility tree.

Before delivery, check the hero at desktop and narrow widths, verify contrast over gradients, and test the available navigation, disclosures, tabs, and motion controls by keyboard. Verify that theme switching preserves contrast if the brief includes it.
