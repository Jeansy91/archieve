<script setup lang="ts">
import { computed, onMounted, onUnmounted, reactive, ref } from "vue";
import { useAction } from "../lib/action";
import { api, ApiError, type AiProvider, type AiSettings } from "../lib/api";
import { session } from "../lib/session";
import SelectBox from "../SelectBox.vue";
import StatusNote from "../StatusNote.vue";

const providers: Record<AiProvider, { name: string; model: string; keys?: string; hint?: string }> = {
  gemini: {
    name: "Gemini",
    model: "gemini-3.8-flash",
    keys: "https://aistudio.google.com/apikey",
    hint: "Den gibt es auch kostenlos, mit Tageslimit.",
  },
  claude: { name: "Claude", model: "claude-sonnet-5-6", keys: "https://platform.claude.com/settings/keys" },
  openai: { name: "OpenAI", model: "", keys: "https://platform.openai.com/api-keys" },
  other: { name: "Andere", model: "" },
};

const { busy, error, run } = useAction();
/** What the server has. Refreshed while the page is open. */
const stored = ref<AiSettings | null>(null);
/** What is being edited. An empty provider means none. */
const form = reactive({ provider: "" as AiProvider | "", address: "", model: "", key: "" });
const models = ref<string[]>([]);
const saved = ref("");

const providerOptions = [
  { value: "", label: "Keiner" },
  ...Object.entries(providers).map(([value, provider]) => ({ value, label: provider.name })),
];
const modelOptions = computed(() => models.value.map((model) => ({ value: model, label: model })));

const chosen = computed(() => (form.provider ? providers[form.provider] : null));
const address = () => (form.provider === "other" ? form.address.trim() : null);
/** The server keeps its key only for the same provider and address. */
const keepsKey = computed(
  () =>
    !!stored.value?.hasKey &&
    form.provider === stored.value.provider &&
    (form.provider !== "other" || form.address.trim() === stored.value.address),
);

function fill(settings: AiSettings) {
  form.provider = settings.provider ?? "";
  form.address = settings.address ?? "";
  form.model = settings.model ?? "";
  form.key = "";
}

function chooseProvider(provider: string) {
  form.provider = provider as AiProvider | "";
  const known = form.provider === (stored.value?.provider ?? "");
  form.model = known ? (stored.value?.model ?? "") : (chosen.value?.model ?? "");
  form.address = stored.value?.address ?? "";
  // A key belongs to one provider only.
  form.key = "";
  models.value = [];
  error.value = saved.value = "";
}

// Counts the saves, so that an older answer does not replace a newer one.
let saves = 0;
async function refresh() {
  const before = saves;
  try {
    const settings = await api.ai();
    if (before !== saves) return;
    // Only the first answer fills the form, later ones must not overwrite what is being typed.
    if (!stored.value) {
      fill(settings);
      error.value = "";
    }
    stored.value = settings;
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (!stored.value) error.value = e.message;
  }
}

let timer: ReturnType<typeof setInterval>;
onMounted(() => {
  refresh();
  timer = setInterval(refresh, 15_000);
});
onUnmounted(() => clearInterval(timer));

const save = () => {
  saved.value = "";
  return run(async () => {
    const provider = form.provider || null;
    const answer = await api.setAi({
      provider,
      address: address(),
      model: provider ? form.model.trim() : "",
      key: (provider && form.key.trim()) || null,
    });
    saves++;
    saved.value = provider ? "Gespeichert." : "Gespeichert. Es schreibt keine KI mehr.";
    form.key = "";
    stored.value = answer ?? (await api.ai());
    fill(stored.value);
  });
};

const loadModels = () => {
  saved.value = "";
  return run(async () => {
    const provider = form.provider as AiProvider;
    const found = await api.aiModels(provider, address(), form.key.trim() || null);
    if (provider === form.provider) models.value = found;
  });
};

const dateFormat = new Intl.DateTimeFormat("de-DE", { dateStyle: "medium", timeStyle: "short" });
const timeFormat = new Intl.DateTimeFormat("de-DE", { timeStyle: "short" });
const pause = computed(() => {
  const until = stored.value?.pausedUntil && new Date(stored.value.pausedUntil);
  if (!until || until.getTime() <= Date.now()) return "";
  const today = until.toDateString() === new Date().toDateString();
  return today ? `${timeFormat.format(until)} Uhr` : dateFormat.format(until);
});
</script>

<template>
  <main class="page ai">
    <h1>Texte von einer KI</h1>
    <p>
      Archieve sammelt Texte von Steam, GOG, Wikipedia und, wenn eingerichtet, IGDB. Eine KI kann daraus einheitliche
      Beschreibungen auf Deutsch und Englisch schreiben. Sie darf dafür nur die gesammelten Texte verwenden, und vor dem
      Speichern wird jeder Text in einem zweiten Schritt mit ihnen abgeglichen.
    </p>
    <p>
      Dabei gehen die Titel der Spiele und diese Texte an den gewählten Anbieter. Ohne KI siehst du die gesammelten Texte.
    </p>

    <section v-if="stored?.provider" class="card" aria-label="Stand">
      <h2>Stand</h2>
      <StatusNote v-if="stored.problem" kind="error">{{ stored.problem }}</StatusNote>
      <p>
        {{ stored.written }} {{ stored.written === 1 ? "Spiel" : "Spiele" }} beschrieben,
        {{ stored.waiting }} {{ stored.waiting === 1 ? "wartet" : "warten" }} noch
      </p>
      <p v-if="pause">Pausiert bis {{ pause }}, dann geht es von selbst weiter.</p>
      <p v-if="stored.unsureCount > 0">
        {{
          stored.unsureCount === 1
            ? "1 Spiel lässt die KI aus, weil seine Zuordnung nicht sicher ist."
            : `${stored.unsureCount} Spiele lässt die KI aus, weil ihre Zuordnung nicht sicher ist.`
        }}
        <RouterLink to="/verwaltung/spiele?ansicht=zuordnung">Zur Zuordnung</RouterLink>
      </p>
    </section>

    <section class="card">
      <h2>Anbieter</h2>
      <form v-if="stored" @submit.prevent="save" @input="saved = ''">
        <!-- Not inside the label: a click on an entry of the list would activate it. -->
        <div class="field">
          <label for="ai-provider">Anbieter</label>
          <SelectBox id="ai-provider" :model-value="form.provider" :options="providerOptions" @update:model-value="chooseProvider" />
        </div>
        <small v-if="!form.provider && stored.hasKey">Beim Speichern wird der gespeicherte Schlüssel gelöscht.</small>
        <template v-if="chosen">
          <label v-if="form.provider === 'other'">
            Adresse
            <input v-model="form.address" type="url" placeholder="http://192.168.1.10:11434/v1/" required />
            <small>Jeder Dienst mit einer OpenAI-kompatiblen Schnittstelle, auch ein lokaler wie Ollama.</small>
          </label>
          <label>
            {{ form.provider === "other" ? "Schlüssel (falls nötig)" : "Schlüssel" }}
            <input
              v-model="form.key"
              type="password"
              autocomplete="new-password"
              :placeholder="keepsKey ? 'Gespeichert' : ''"
              :required="form.provider !== 'other' && !keepsKey"
            />
            <small v-if="keepsKey">Schlüssel ist gespeichert. Leer lassen, um ihn zu behalten.</small>
            <small v-if="chosen.keys">
              <a :href="chosen.keys" target="_blank" rel="noopener noreferrer">Schlüssel bei {{ chosen.name }} holen</a>.
              {{ chosen.hint }}
            </small>
          </label>
          <div class="field">
            <label for="ai-model">Modell</label>
            <SelectBox
              id="ai-model"
              v-model="form.model"
              :options="modelOptions"
              editable
              required
              @update:model-value="saved = ''"
            />
            <small v-if="models.length">
              {{ models.length === 1 ? "1 Modell geladen." : `${models.length} Modelle geladen.` }}
            </small>
          </div>
          <div class="actions">
            <button type="button" class="quiet" :disabled="busy" @click="loadModels">Modelle laden</button>
          </div>
        </template>
        <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
        <StatusNote v-if="saved" kind="success">{{ saved }}</StatusNote>
        <button :disabled="busy">Speichern</button>
      </form>
      <StatusNote v-else-if="error" kind="error">{{ error }}</StatusNote>
      <StatusNote v-else kind="loading">Einstellungen werden geladen …</StatusNote>
    </section>
  </main>
</template>
