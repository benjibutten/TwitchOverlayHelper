"use strict";

/* What the overlay and the pet inspector have to agree about: how a drawing is made safe to show,
   how a spritesheet is measured, and which row of it a behavior is drawn from. Shared so the
   inspector shows a pet exactly as the overlay will.

   A plain script rather than a module: both pages load it before their own, and everything here is
   a global they then share. */

/* Shown when a pet's drawing cannot be fetched at all – an empty patch of ground would look like
   the overlay was broken. */
const FALLBACK_BODY = `<svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
  <circle cx="50" cy="60" r="30" fill="var(--accent)" opacity="0.9" />
  <circle class="eye" cx="41" cy="55" r="4" fill="#141B26" />
  <circle class="eye" cx="59" cy="55" r="4" fill="#141B26" />
  <path d="M43 70 Q50 75 57 70" stroke="#141B26" stroke-width="2.5" fill="none" stroke-linecap="round" />
</svg>`;

/* Hatch-pet sheets are eight cells wide, and a cell is 192×208. Everything below is that grid. */
const SPRITE_COLS = 8;
const SPRITE_CELL_W = 192;
const SPRITE_CELL_H = 208;

/* A drawing is a file in the streamer's own pets folder, but a pet downloaded from someone else is
   a stranger's markup – and the pages that show it carry the dock's access key. Every body is
   therefore parsed into an inert document and stripped of scripts, event handlers, outbound
   references and everything that is not SVG before it is allowed near the DOM. Ordinary drawing
   markup, animations included, passes through untouched.

   The checked nodes themselves go into the page. Written out as text and parsed a second time,
   harmless markup can come back as something else. */
const SVG_NS = "http://www.w3.org/2000/svg";
const UNSAFE_TAGS = new Set(["script", "foreignobject", "iframe", "object", "embed"]);
const URL_ATTRS = new Set(["href", "xlink:href", "src"]);

/* CSS can fetch too (a background, a mask, a filter, a font, an @import), and a request leaving
   the page hands the streamer's address to whoever wrote the pet. Declarations are scrubbed rather
   than dropped, so a drawing animated by its own <style> block keeps working.

   Comments and backslashes are removed first, because both can hide a reference from a pattern
   match: a comment inside the word, or a hex escape for a letter. The only loss is a stray escape
   in a `content` string. */
const CSS_COMMENT = /\/\*[\s\S]*?\*\//g;
const CSS_BACKSLASH = /\\/g;
const CSS_AT_RULE = /@(import|namespace)[^;{}]*;?/gi;
/* A reference to somewhere inside the drawing (a gradient, a mask, a filter) fetches nothing and
   is kept. The optional quote is skipped by the lookahead, so `url("#grad")` counts as local. The
   closing parenthesis is optional, as it is to a browser when the text ends. */
const CSS_URL = /url\((?!\s*['"]?\s*#)[^)]*\)?/gi;
/* The functions that take an address as a plain string, without url(). */
const CSS_STRING_URL = /(image-set|image|src)\(/gi;

function sanitizeCss(text) {
  return text
    .replace(CSS_COMMENT, "")
    .replace(CSS_BACKSLASH, "")
    // A space rather than nothing, so the text on either side cannot join into a new rule.
    .replace(CSS_AT_RULE, " ")
    // Left pointing at nothing rather than taken out: a paint or a mask whose declaration vanished
    // falls back to something visible, and a drawing missing half its fills reads as a broken pet
    // rather than a safe one.
    .replace(CSS_URL, "url(#)")
    .replace(CSS_STRING_URL, "none(");
}

/* The drawing in a pet's file as an inert element, or null when there is none. */
function parseBody(markup) {
  // Parsed as HTML rather than XML: nothing runs and nothing is fetched either way, but the HTML
  // parser forgives the hand-edited files a streamer is invited to write.
  return new DOMParser().parseFromString(markup, "text/html").body.querySelector("svg");
}

/* The drawing of one species, safe to put in the page and with ids of its own. A file without a
   drawing gives the fallback figure. */
function drawingFrom(markup, species) {
  const svg = parseBody(markup) || parseBody(FALLBACK_BODY);
  scrub(svg);
  scopeIds(svg, species);
  return svg;
}

/* Makes an element and everything in it safe, and returns how many things had to be changed. */
function scrub(el) {
  let changed = 0;
  for (const attr of [...el.attributes]) {
    const name = attr.name.toLowerCase();
    const value = attr.value.trim().toLowerCase();
    if (name.startsWith("on") ||
        // <set attributeName="onclick" …> would otherwise smuggle a handler back in, and
        // attributeName="href" an address.
        (name === "attributename" && (value.startsWith("on") || URL_ATTRS.has(value))) ||
        // Only local fragments survive, so no javascript: link and no call home for a tracking pixel.
        (URL_ATTRS.has(name) && !value.startsWith("#"))) {
      el.removeAttributeNode(attr);
      changed++;
      continue;
    }
    // Every attribute, not only style: fill, filter, mask and clip-path reach the network the same
    // way, and an animation can carry their values under other names.
    const safe = sanitizeCss(attr.value);
    if (safe !== attr.value) { attr.value = safe; changed++; }
  }
  for (const child of [...el.children]) {
    const tag = child.tagName.toLowerCase();
    // HTML can sit inside a <desc> or a <title>, with its own ways to run and to fetch.
    if (child.namespaceURI !== SVG_NS || UNSAFE_TAGS.has(tag)) { child.remove(); changed++; continue; }
    if (tag === "style") {
      // A stylesheet is text rather than markup, so the scrub has to reach inside it. Always
      // written back: an element inside the style splits its text, and could hide a rule.
      const safe = sanitizeCss(child.textContent);
      if (safe !== child.textContent) changed++;
      child.textContent = safe;
    }
    changed += scrub(child);
  }
  return changed;
}

/* Ids inside a body are local to that pet: two pets copied from the same file would otherwise
   fight over the same gradient, and the first one in the DOM would win for both. */
function scopeIds(svg, species) {
  const scoped = (css) => css.replace(/url\(\s*(['"]?)\s*#/gi, `url($1#${species}--`);
  for (const el of [svg, ...svg.querySelectorAll("*")]) {
    for (const attr of el.attributes) {
      const name = attr.name.toLowerCase();
      if (name === "id") attr.value = `${species}--${attr.value}`;
      else if (URL_ATTRS.has(name)) attr.value = attr.value.trim().replace("#", `#${species}--`);
      else attr.value = scoped(attr.value);
    }
    if (el.tagName.toLowerCase() === "style") el.textContent = scoped(el.textContent);
  }
}

/* Which halo a species wears. The tiers are written by hand into pet.json, so anything
   unrecognised, and every common pet, is left plain. */
const RARITY_CLASSES = {
  "ovanlig": "rarity-uncommon",
  "sällsynt": "rarity-rare",
  "legendarisk": "rarity-legendary",
};

/* What a sheet actually holds: how many rows, how many drawn frames each row carries, and which of
   the sixteen look directions were filled in. A short animation leaves the rest of its row empty,
   so the frame count is read out of the pixels rather than assumed. */
function measureSprite(img, fallbackRows) {
  // Cells are 192×208, so the row count falls out of the sheet's own proportions; the version in
  // pet.json only settles a sheet whose measurements say something else entirely.
  const measured = Math.round((img.height * SPRITE_COLS * SPRITE_CELL_W) / (img.width * SPRITE_CELL_H));
  const rows = measured === 9 || measured === 11 ? measured : fallbackRows;

  const canvas = document.createElement("canvas");
  canvas.width = img.width;
  canvas.height = img.height;
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  ctx.drawImage(img, 0, 0);
  const cellW = img.width / SPRITE_COLS;
  const cellH = img.height / rows;

  const used = (row, col) => {
    const data = ctx.getImageData(Math.round(col * cellW), Math.round(row * cellH), Math.floor(cellW), Math.floor(cellH)).data;
    for (let i = 3; i < data.length; i += 4) if (data[i] > 0) return true;
    return false;
  };

  const frames = [];
  for (let row = 0; row < Math.min(rows, 9); row++) {
    let count = 0;
    for (let col = 0; col < SPRITE_COLS; col++) if (used(row, col)) count = col + 1;
    frames.push(count);
  }

  const lookUsed = [];
  if (rows >= 11) for (let dir = 0; dir < 16; dir++) lookUsed.push(used(9 + (dir >> 3), dir & SPRITE_COLS - 1));
  return { rows, frames, lookUsed, hasLook: lookUsed.some(Boolean) };
}

/* What a behavior does to a spritesheet: the row it draws from, the pace that row is played at, and
   whether it loops or plays through once and holds its last frame. First match wins, so the order
   is the precedence of the overlay's classes.

   A pace left out is the sheet's own fps. The three that name one (a wave, a slump, a wait) run
   at roughly half pace. These are the defaults for every pet. */
const SPRITE_BEHAVIORS = [
  { cls: "sleep", row: 6, fps: 4, loop: true },
  { cls: "sad", row: 5, fps: 4 },
  { cls: "walk", row: 1, loop: true }, // row 2 when it faces the other way; see spriteRowFor
  { cls: "wave", row: 3, fps: 5 },
  { cls: "jump", row: 4 },
  // Dancing and fighting share the running row, and a run cycle is drawn to be looped: playing it
  // through once would read as a twitch rather than a dance.
  { cls: "dance", row: 7, loop: true },
  { cls: "fight", row: 7, loop: true },
  { cls: "cook", row: 8, loop: true },
];

/* Standing still has no class, so idle is a behavior of its own; rows that fall back to idle use
   it too. */
const IDLE_BEHAVIOR = { cls: "", row: 0, loop: true };

const SPRITE_BEHAVIOR_BY_CLASS = new Map(SPRITE_BEHAVIORS.map((entry) => [entry.cls, entry]));

function spriteBehaviorFor(classList) {
  for (const entry of SPRITE_BEHAVIORS) if (classList.contains(entry.cls)) return entry;
  return IDLE_BEHAVIOR;
}

/* The row a behavior is drawn from. Takes the classes rather than a pet, so the inspector can
   call it too. */
function spriteRowFor(classList, facingLeft) {
  const behavior = spriteBehaviorFor(classList);
  if (behavior.cls === "walk") return facingLeft ? 2 : 1;
  return behavior.row;
}

/* Which frame of a row is on screen.

   Counted from the moment the behavior began, so a one-shot starts on frame 0 and pets of the same
   species do not animate in step. A loop wraps round; a one-shot holds its last frame. */
function spriteFrameAt(behavior, frames, sheetFps, nowMs, startedMs, speed) {
  const count = Math.max(1, frames || 1);
  const step = Math.floor((Math.max(0, nowMs - (startedMs || 0)) / 1000) * spriteFps(behavior, sheetFps, speed));
  return behavior.loop ? step % count : Math.min(count - 1, step);
}

/* The pace a row is played at: the behavior's own if it has one, the sheet's otherwise, scaled by
   the streamer's animation speed. Never below 0.5 fps, so no setting can freeze a pet mid-step. */
function spriteFps(behavior, sheetFps, speed) {
  return Math.max(0.5, (behavior.fps || sheetFps || 10) * (speed > 0 ? speed : 1));
}

/* How long one pass of a row takes, in milliseconds. A one-shot behavior keeps its class for
   exactly this long. */
function spriteRunMs(behavior, frames, sheetFps, speed) {
  return Math.round((Math.max(1, frames || 1) / spriteFps(behavior, sheetFps, speed)) * 1000);
}
