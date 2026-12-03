import type { TFunction } from "i18next";

// Klartext zu Fehlercodes, die ein Host beim Installieren eines Updates meldet (Windows: HRESULT).
// Die Texte stehen in i18n unter "updateErrors" (Schlüssel "code_<Code>"), damit sie übersetzt sind;
// hier steht nur, zu welchen Codes es einen Text gibt.

const known = [
  "0x800F0991",
  "0x800F0984",
  "0x800F0831",
  "0x800F081F",
  "0x80073701",
  "0x800F0922",
  "0x80070070",
  "0x80070020",
  "0x8007000E",
  "0x80248007",
  "0x8024200B",
  "0x80070643",
  "0x80246007",
  "0x80240017",
  "0x80070005",
  "0x80240016",
  "0x8024402C",
  "0x8024401C",
  "0x80244022",
  "0x8024A000",
  "0x80070422",
] as const;

/** Einheitliche Schreibweise: "0x" klein, Hex-Ziffern groß (so schickt es der Agent). */
function canonical(code: string): string | null {
  const m = /^0x([0-9a-f]{1,8})$/i.exec(code.trim());
  return m ? `0x${m[1].toUpperCase()}` : null;
}

/** Klartext zu einem Fehlercode in der Sprache des Benutzers; null, wenn der Code hier nicht steht. */
export function explainUpdateError(t: TFunction, code: string | null | undefined): string | null {
  const normalized = code ? canonical(code) : null;
  const hit = normalized ? known.find((c) => c === normalized) : undefined;
  return hit ? t(`updateErrors.code_${hit}`) : null;
}
