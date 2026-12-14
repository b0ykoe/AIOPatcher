import type { ContainerItem } from "../../api";

/** Glob wie HoldPatterns im Server: * und ?, ohne Groß/Klein, über den ganzen Text. */
function glob(pattern: string, text: string): boolean {
  const escaped = pattern.replace(/[.+^${}()|[\]\\]/g, "\\$&").replace(/\*+/g, ".*").replace(/\?/g, ".");
  return new RegExp(`^${escaped}$`, "i").test(text);
}

const hits = (patterns: string[], candidates: string[]) => patterns.some((p) => candidates.some((x) => glob(p, x)));

const split = (patterns: string) => patterns.split(",").map((p) => p.trim()).filter(Boolean);

/** Gehört der Container zur Auswahl der Gruppe? Wie ContainerPlans.Matches: Name, Image (auch ohne Registry und Tag), Stack, Stack/Dienst. */
export function matchesContainer(include: string, exclude: string, c: Pick<ContainerItem, "name" | "image" | "compose">): boolean {
  const image = c.image.split("@")[0];
  const slash = image.lastIndexOf("/");
  const colon = image.lastIndexOf(":");
  const untagged = colon > slash ? image.slice(0, colon) : image;
  const candidates = [c.name, c.image, untagged, untagged.slice(slash + 1), c.compose?.split("/")[0], c.compose].filter((x): x is string => !!x);
  return selected(include, exclude, candidates);
}

/** App mit eigenem Update-Skript: Muster gelten für die App als Ganzes (Rezept oder Stack), nicht für ihre einzelnen Container. */
export const matchesApp = (include: string, exclude: string, recipe: string, project: string) => selected(include, exclude, [recipe, project]);

const selected = (include: string, exclude: string, candidates: string[]) =>
  !hits(split(exclude), candidates) && (split(include).length === 0 || hits(split(include), candidates));
