import { languageNames, type GamePage } from "./api";
import { session } from "./session";

/** Where the found texts come from, for example "wikipedia:de:Portal_(Computerspiel)". */
export const sourcesOf = (game: GamePage | null) => game?.descriptionSources?.split(" ").filter(Boolean) ?? [];

/** What is to tell about the shown description. */
export function originOf(game: GamePage | null) {
  if (!game?.description) return null;
  const { descriptionLanguage: language, hasOwnDescription } = game;
  const other = language && language !== session.user?.descriptionLanguage ? `Nur auf ${languageNames[language]} vorhanden.` : "";

  // The Wikipedia article in the language of the text, if there is one.
  const articles = (hasOwnDescription ? [] : sourcesOf(game)).flatMap((s) => {
    const found = /^wikipedia:(de|en):(.+)$/.exec(s);
    return found ? [{ language: found[1], address: `https://${found[1]}.wikipedia.org/wiki/${encodeURIComponent(found[2]!)}` }] : [];
  });
  const article = (articles.find((a) => a.language === language) ?? articles[0])?.address;
  return { other, article };
}
