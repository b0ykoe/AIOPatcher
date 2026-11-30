/** Farben und Formate für Bewertungen (CVSS 0–10, EPSS 0–1), damit sie überall gleich aussehen. */

/** CVSS-Basiswert → Farbe: kritisch ab 9, hoch ab 7, mittel ab 4, darunter niedrig. */
export const cvssColor = (score: number | null | undefined) =>
  score === null || score === undefined ? "gray" : score >= 9 ? "red" : score >= 7 ? "orange" : score >= 4 ? "yellow" : "teal";

/** Einstufung der NVD → dieselben Farben wie cvssColor. */
export const severityColor = (s: string | null | undefined) =>
  s === "CRITICAL" ? "red" : s === "HIGH" ? "orange" : s === "MEDIUM" ? "yellow" : s === "LOW" ? "teal" : "gray";

/** EPSS → Farbe: ab 10 % rot, ab 1 % orange. */
export const epssColor = (e: number | null | undefined) =>
  e === null || e === undefined ? "gray" : e >= 0.1 ? "red" : e >= 0.01 ? "orange" : "gray";

/** EPSS als Prozent, unter 1 % mit zwei Nachkommastellen. */
export const pct = (e: number) => `${(e * 100).toFixed(e < 0.01 ? 2 : 1)}%`;
