"use strict";

/* The room around the pet on pet-preview.html: the backdrops and the two buttons. The pet itself is
   pets.js. */

const BACKGROUNDS = [
  { label: "Mörk spelbild", color: "#141A2E" },
  { label: "Ljus spelbild", color: "#C9B49A" },
  { label: "Greenscreen", color: "#00B140" },
  { label: "Svart", color: "#000000" },
  { label: "Rutmönster – genomskinligt", color: "" },
];

const swatches = document.getElementById("swatches");
for (const entry of BACKGROUNDS) {
  const button = document.createElement("button");
  button.className = "swatch";
  button.title = entry.label;
  button.style.background = entry.color || "repeating-conic-gradient(#2A2E3D 0% 25%, #1B1F2C 0% 50%) 0 0 / 12px 12px";
  button.addEventListener("click", () => {
    document.body.classList.toggle("checker", entry.color === "");
    document.body.style.backgroundColor = entry.color;
    for (const other of swatches.children) other.classList.toggle("on", other === button);
  });
  swatches.appendChild(button);
}
swatches.firstElementChild.classList.add("on");

document.getElementById("respawnBtn").addEventListener("click", respawnPreview);
document.getElementById("buddyBtn").addEventListener("click", spawnBuddy);
