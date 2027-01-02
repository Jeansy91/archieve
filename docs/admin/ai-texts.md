# Descriptions written by an AI

This is optional. An AI can turn the texts from Steam and GOG, and from [IGDB](metadata.md#igdb) if you set it up, into descriptions with the same structure for all games, in German and English. Each has a headline, an introduction, up to three sections with bullet points and a closing sentence.

![The page for the AI](../screenshots/ai-light.webp)

## Set it up

1. Open **Verwaltung** > **KI** (AI) as an admin, in the browser.
2. Choose the provider: Gemini, Claude, OpenAI or **Andere** (other).
3. Enter your API key. A free one for Gemini is at [aistudio.google.com/apikey](https://aistudio.google.com/apikey).
4. Choose a model. **Modelle laden** lists those of the provider. Then pick one in the field, or type a name.
5. Save.

It runs in the background, one game after another. If the provider's limit is reached, such as the daily limit of a free key, Archieve pauses and continues by itself.

## What the AI may write

- It writes only for games whose [match](metadata.md#matching) is certain or chosen by you. The page shows how many are left out because of that. **Von der KI neu schreiben** on the tab **Metadaten** of a game in the **Verwaltung** confirms the entry and writes the text. The button shows that the AI is at work, and the new text appears by itself.
- It gets the collected texts and is told to use nothing else. A second step compares every text with its sources and corrects it. That at least doubles the number of requests, and mistakes are still possible.
- Your own text always comes first and is never overwritten.

## What is sent

Title, edition and the texts from Steam, GOG and IGDB go to the provider you choose. Nothing else.

The key is stored only in `/data/ai.json`, not in the database and therefore not in the [backups](backup-and-updates.md). If you change the provider or the address, you have to enter it again.

## Your own model

**Andere** works with every service that speaks the OpenAI API, for example [Ollama](https://ollama.com) at `http://<host>:11434/v1/`. It needs a context of at least 16,000 tokens, so set `OLLAMA_CONTEXT_LENGTH=16384` or more there. Without a graphics card a single game takes long.

> [!NOTE]
> The connection to the providers is tested with simulated answers so far. Please report it if one of them does not work.
