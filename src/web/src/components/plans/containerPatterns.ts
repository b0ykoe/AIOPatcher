import type { ContainerItem } from "../../api";

/** Glob wie HoldPatterns im Server: * und ?, ohne Groß/Klein, über den ganzen Text. */
function glob(pattern: string, text: string): boolean {
  const escaped = pattern.replace(/[.+^${}()|[\]\\]/g, "\\$&").replace(/\*+/g, ".*").replace(/\?/g, ".");
  return new RegExp(`^${escaped}$`, "i").test(text);
}

const split = (patterns: string) => patterns.split(",").map((p) => p.trim()).filter(Boolean);

/** Gehört der Container zur Auswahl der Gruppe? Wie ContainerPlans.Matches: Name, Image (auch ohne Registry und Tag), Stack, Stack/Dienst. */
export function matchesContainer(include: string, exclude: string, c: Pick<ContainerItem, "name" | "image" | "compose">): boolean {
  const image = c.image.split("@")[0];
  const slash = image.lastIndexOf("/");
  const colon = image.lastIndexOf(":");
  const untagged = colon > slash ? image.slice(0, colon) : image;
  const candidates = [c.name, c.image, untagged, untagged.slice(slash + 1), c.compose?.split("/")[0], c.compose].filter((x): x is string => !!x);
  const hit = (patterns: string[]) => patterns.some((p) => candidates.some((x) => glob(p, x)));
  return !hit(split(exclude)) && (split(include).length === 0 || hit(split(include)));
}
