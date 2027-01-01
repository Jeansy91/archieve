<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from "vue";
import { useRouter } from "vue-router";
import DescriptionEditor from "../DescriptionEditor.vue";
import FoldedText from "../FoldedText.vue";
import StatusNote from "../StatusNote.vue";
import { formatDate, useAction } from "../lib/action";
import { api, ApiError, type GamePage, type ManagedGame, type MatchLink, type WritingStatus } from "../lib/api";
import { originOf, sourcesOf } from "../lib/description";
import { matchVisit, shopName } from "../lib/matching";
import { session } from "../lib/session";

const props = defineProps<{
  id: string;
  game: GamePage;
  entry: ManagedGame | null;
  /** The details are still looked up. */
  searching: boolean;
}>();
const emit = defineEmits<{ changed: [GamePage] }>();

const shopOf = (link: MatchLink) => shopName(link.source) ?? link.name ?? "Eintrag";
const entries = computed(() => [
  { title: "Text", links: props.game.match.texts },
  { title: "Bilder", links: props.game.match.pictures },
].filter((row) => row.links.length));
const unsure = computed(() => props.game.match.state === "unsure" || props.game.match.state === null);

const router = useRouter();
function openMatch() {
  matchVisit.value = { id: props.id };
  router.push({ name: "match", params: { id: props.id } });
}
/** Back from matching, the focus returns to the button that led there. */
const savedNote = ref("");
onMounted(async () => {
  const visit = matchVisit.value;
  if (visit?.id !== props.id) return;
  matchVisit.value = null;
  if (visit.savedTitle !== undefined) savedNote.value = "Die Zuordnung ist gespeichert.";
  await nextTick();
  document.getElementById("change-match")?.focus();
});

const { busy, error, run } = useAction();
const edition = ref(props.game.edition ?? "");
const editionSaved = ref(false);
watch(
  () => props.game.edition,
  (now) => (edition.value = now ?? ""),
);
const saveEdition = () => {
  editionSaved.value = false;
  return run(async () => {
    emit("changed", await api.setEdition(props.id, edition.value));
    editionSaved.value = true;
  });
};

const describing = ref(false);
async function closeEditor() {
  describing.value = false;
  await nextTick();
  document.getElementById("change-description")?.focus();
}

const sources = computed(() => sourcesOf(props.game));
const origin = computed(() => originOf(props.game));

const hasAi = ref(false);
const rewriting = useAction();
const rewrite = () =>
  rewriting.run(async () => {
    await api.rewriteDescription(props.id);
    writing.value = { state: "writing", problem: null, pausedUntil: null };
    written.value = false;
    askWriting();
  });

/** The last known state of a requested text. */
const writing = ref<WritingStatus | null>(null);
/** A requested text arrived while the page was open. */
const written = ref(false);
const isWaiting = (status: WritingStatus | null) => status?.state === "writing" || status?.state === "paused";

let timer: number | undefined;
// Answers to older questions are dropped.
let question = 0;
let isGone = false;
function stopAsking() {
  question++;
  clearTimeout(timer);
}
const askLater = () => (timer = window.setTimeout(askWriting, writing.value?.state === "paused" ? 30_000 : 3_000));
async function askWriting() {
  stopAsking();
  if (isGone) return;
  const asked = question;
  try {
    const answer = await api.rewriteStatus(props.id);
    if (asked !== question) return;
    if (answer.state === "idle" && isWaiting(writing.value)) {
      const page = await api.game(props.id);
      if (asked !== question) return;
      // It may also end without a new text, for example if the AI was switched off.
      written.value = page.hasOwnDescription || page.description !== props.game.description;
      emit("changed", page);
    }
    writing.value = answer;
    if (isWaiting(answer)) askLater();
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (asked === question) askLater();
  }
}
// Also on opening the page, a text may have been asked for before.
watch(
  () => hasAi.value && sources.value.length > 0,
  (can) => can && askWriting(),
);
onUnmounted(() => {
  isGone = true;
  stopAsking();
});

const timeFormat = new Intl.DateTimeFormat("de-DE", { timeStyle: "short" });
function continuesAt(iso: string) {
  const until = new Date(iso);
  const day = until.toDateString() === new Date().toDateString() ? "" : `am ${formatDate(iso)} `;
  return `Weiter geht es ${day}um ${timeFormat.format(until)}.`;
}

/** What is to tell about a requested text. */
const writingNote = computed(() => {
  const { state, problem, pausedUntil } = writing.value ?? {};
  if (state === "writing") return "Der neue Text erscheint hier von selbst. Das kann ein paar Minuten dauern.";
  if (state === "paused") return [problem, pausedUntil && continuesAt(pausedUntil)].filter(Boolean).join(" ");
  if (state === "failed") return ["Die KI konnte keinen neuen Text schreiben.", problem].filter(Boolean).join(" ");
  if (!written.value) return "";
  return props.game.hasOwnDescription ? "Der neue Text ist fertig. Angezeigt wird weiter dein eigener." : "Der neue Text ist da.";
});
const writingKind = computed(() => {
  const state = writing.value?.state;
  if (state === "failed") return "error";
  if (state === "writing") return "loading";
  return state === "paused" ? "empty" : "success";
});
onMounted(() => {
  // Without an answer the button just stays away.
  api.ai().then((ai) => (hasAi.value = !!ai.provider), () => {});
});
</script>

<template>
  <section class="block" aria-labelledby="matching">
    <h2 id="matching">Zuordnung und Bilder</h2>
    <div class="line">
      <span>
        <template v-if="unsure">
          <b>{{ entry?.suggestion ?? "Nichts gefunden" }}</b>
          <small>Noch nicht bestätigt</small>
        </template>
        <template v-else-if="entries.length">
          <span v-for="row in entries" :key="row.title">
            {{ row.title }} von
            <template v-for="(link, i) in row.links" :key="link.source">
              <template v-if="i">, </template>
              <a v-if="link.address" :href="link.address" :title="link.name ?? undefined" target="_blank" rel="noopener noreferrer">{{ shopOf(link) }}</a>
              <span v-else :title="link.name ?? undefined">{{ shopOf(link) }}</span>
            </template>
          </span>
        </template>
        <b v-else>Kein Eintrag zugeordnet</b>
      </span>
      <button id="change-match" type="button" class="quiet" @click="openMatch">{{ unsure ? "Auswählen" : "Ändern" }}</button>
    </div>
    <StatusNote v-if="savedNote" kind="success">{{ savedNote }}</StatusNote>
  </section>

  <section class="block" aria-labelledby="details">
    <h2 id="details">Angaben</h2>
    <form class="edition" @submit.prevent="saveEdition">
      <label>
        Edition
        <input v-model="edition" maxlength="60" placeholder="z. B. Gold Edition" @input="editionSaved = false" />
        <small>Leer lassen, um sie zu entfernen.</small>
      </label>
      <button class="quiet" :disabled="busy || edition.trim() === (game.edition ?? '')">Speichern</button>
    </form>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <StatusNote v-if="editionSaved" kind="success">Gespeichert.</StatusNote>

    <h3>Beschreibung</h3>
    <DescriptionEditor v-if="describing" :game="game" @changed="(saved) => emit('changed', saved)" @close="closeEditor" />
    <div v-else-if="game.description" class="description">
      <FoldedText :text="game.description" :lang="game.descriptionLanguage ?? undefined">
        <p v-if="origin?.article" class="origin">
          <a :href="origin.article" title="Wikipedia, CC BY-SA 4.0" target="_blank" rel="noopener noreferrer">Quelle</a>
        </p>
      </FoldedText>
      <p v-if="origin?.other" class="origin">{{ origin.other }}</p>
    </div>
    <StatusNote v-else-if="searching" kind="loading">Beschreibung wird gesucht …</StatusNote>
    <StatusNote v-else-if="game.detailsPending" kind="empty">
      Die Beschreibung lässt sich gerade nicht laden. Schau in ein paar Minuten noch einmal vorbei.
    </StatusNote>
    <StatusNote v-else kind="empty" icon="text">Zu diesem Spiel gibt es noch keine Beschreibung.</StatusNote>
    <div class="describing">
      <div v-if="!describing && !searching" class="actions">
        <button id="change-description" class="quiet" @click="describing = true">
          {{ game.description ? "Beschreibung bearbeiten" : "Beschreibung schreiben" }}
        </button>
        <button
          v-if="hasAi && sources.length"
          class="quiet"
          :class="{ working: writing?.state === 'writing' }"
          :disabled="isWaiting(writing) || rewriting.busy.value"
          @click="rewrite"
        >
          <!-- Both labels share one place, so that the button keeps its width. -->
          <span class="labels">
            <span :class="{ off: writing?.state === 'writing' }">Von der KI neu schreiben</span>
            <span :class="{ off: writing?.state !== 'writing' }">
              <span class="busy-bars" aria-hidden="true"><i></i><i></i><i></i></span>
              KI schreibt …
            </span>
          </span>
        </button>
      </div>
      <StatusNote
        v-if="writingNote"
        :key="writing?.state"
        :kind="writingKind"
        :role="writing?.state === 'failed' ? 'alert' : 'status'"
      >
        {{ writingNote }}
      </StatusNote>
      <StatusNote v-if="rewriting.error.value" kind="error">{{ rewriting.error.value }}</StatusNote>
    </div>
  </section>
</template>
