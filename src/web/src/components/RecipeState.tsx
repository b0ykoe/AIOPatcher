import { Badge, Code, Group, Text, Tooltip } from "@mantine/core";
import { useTranslation } from "react-i18next";
import { formatRelative, type ContainerRecipe } from "../api";

/** Stand einer App mit eigenem Update-Skript: neue Version, aktuell, nicht prüfbar oder auf dem Host nicht freigegeben. */
export function RecipeState({ recipe }: { recipe: ContainerRecipe }) {
  const { t } = useTranslation();
  if (!recipe.allowed) {
    return (
      <Text size="xs" c="dimmed">
        {t("containers.recipeNotAllowed")} <Code>sudo aiopatcher-agent policy set allowUpdateRecipes true</Code>
      </Text>
    );
  }

  const installed = recipe.installed && <Text size="xs" c="dimmed">{t("containers.recipeInstalled", { version: recipe.installed })}</Text>;
  const checked = recipe.checkedAt ? t("security.checked", { when: formatRelative(recipe.checkedAt) }) : "";
  const failed = recipe.checkError && (
    <Tooltip label={[recipe.checkError, checked].filter(Boolean).join(" ")} multiline w={300}>
      <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{t("containers.recipeCheckFailed")}</Text>
    </Tooltip>
  );
  if (failed && !recipe.available) return <Group gap="xs">{failed}{installed}</Group>;
  if (!recipe.checkedAt) return <Text size="xs" c="dimmed">{t("containers.recipeUnchecked")}</Text>;
  return (
    <Group gap="xs">
      <Tooltip label={checked}>
        {recipe.available
          ? <Badge size="sm" color="blue">{t("containers.recipeNew")}</Badge>
          : <Badge size="sm" color="teal">{t("security.upToDate")}</Badge>}
      </Tooltip>
      {recipe.available
        ? <Text size="xs" c="dimmed">{recipe.installed ? `${recipe.installed} → ${recipe.available}` : recipe.available}</Text>
        : installed}
      {failed /* die Version ist von der letzten gelungenen Prüfung und zählt weiter als Update */}
    </Group>
  );
}
