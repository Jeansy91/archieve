<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, useTemplateRef, type ComponentPublicInstance } from "vue";
import MediaViewer from "./MediaViewer.vue";
import { useAction } from "./lib/action";
import { api, type GamePage, type PictureChange, type PictureChoices, type PictureKind, type PictureOffer, type PictureOffers } from "./lib/api";

const props = defineProps<{ id: string; title: string }>();
const emit = defineEmits<{ saved: [GamePage]; cancel: [] }>();

/** `limit`: how many can be chosen. */
const kinds: Record<PictureKind, { title: string; one: string; limit: number }> = {
  cover: { title: "Cover", one: "Cover", limit: 1 },
  banner: { title: "Banner", one: "Banner", limit: 1 },
  logo: { title: "Logo", one: "Logo", limit: 1 },
  screenshots: { title: "Gameplay-Bilder", one: "Gameplay-Bild", limit: 12 },
};

const loading = useAction();
const saving = useAction();
const offers = ref<PictureOffers | null>(null);

/** `auto`: Archieve chooses. */
interface Choice {
  ids: string[];
  auto: boolean;
}
const choices = reactive<Partial<Record<PictureKind, Choice>>>({});
const replace = reactive<Partial<Record<PictureKind, boolean>>>({});
const expanded = reactive(new Set<PictureKind>());
/** Previews that cannot be shown. */
const broken = reactive(new Set<string>());

const stored = (k: PictureChoices) =>
  k.offers
    .filter((o) => o.picked !== null)
    .sort((a, b) => a.picked! - b.picked!)
    .map((o) => o.id);
const load = () =>
  loading.run(async () => {
    const found = await api.pictureOffers(props.id);
    for (const k of found.kinds) choices[k.kind] = { ids: stored(k), auto: !k.isPicked };
    offers.value = found;
  });

const root = useTemplateRef("root");
const heading = useTemplateRef("heading");
onMounted(() => {
  heading.value?.focus();
  load();
});

const key = (kind: PictureKind, id: string) => `${kind} ${id}`;
const shown = (kind: PictureKind, ids: string[]) => ids.filter((id) => !broken.has(key(kind, id)));
const chosen = (kind: PictureKind) => shown(kind, choices[kind]!.ids);
const position = (kind: PictureKind, id: string) => chosen(kind).indexOf(id);
const full = (kind: PictureKind) => kinds[kind].limit > 1 && chosen(kind).length >= kinds[kind].limit;

function choose(kind: PictureKind, id: string) {
  const choice = choices[kind]!;
  const rest = choice.ids.filter((x) => x !== id);
  if (rest.length < choice.ids.length) choice.ids = rest;
  else choice.ids = kinds[kind].limit === 1 ? [id] : [...choice.ids, id];
  choice.auto = !choice.ids.length;
}
const automatic = (kind: PictureKind) => (choices[kind] = { ids: [], auto: true });

/** What is to send for a kind, null if it stays. */
function change(k: PictureChoices) {
  if (k.state === "own") return null;
  if (choices[k.kind]!.auto) return k.isPicked ? [] : null;
  const now = chosen(k.kind);
  return !now.length || String(now) === String(shown(k.kind, stored(k))) ? null : now;
}
const changed = computed(() => (offers.value?.kinds ?? []).filter((k) => change(k)));
const unanswered = computed(() => changed.value.filter((k) => k.state === "unknown" && !replace[k.kind]));
const applied = ref(false);

const questions: Record<PictureKind, string> = {
  cover: "Auch das Cover im Ordner ersetzen, bei dem Archieve nicht weiß, ob es von dir ist",
  banner: "Auch das Banner im Ordner ersetzen, bei dem Archieve nicht weiß, ob es von dir ist",
  logo: "Auch das Logo im Ordner ersetzen, bei dem Archieve nicht weiß, ob es von dir ist",
  screenshots: "Auch die Gameplay-Bilder im Ordner ersetzen, bei denen Archieve nicht weiß, ob sie von dir sind",
};
const ownNote = (kind: PictureKind) =>
  kind === "screenshots"
    ? "Im Ordner liegen eigene Bilder. Archieve ersetzt sie nicht."
    : "Im Ordner liegt ein eigenes Bild. Archieve ersetzt es nicht.";

// About two rows at first, so the number of columns matters.
const columns = reactive<Partial<Record<PictureKind, number>>>({});
const observer = new ResizeObserver((entries) => {
  for (const { target } of entries) {
    const list = target as HTMLElement;
    columns[list.dataset.kind as PictureKind] = getComputedStyle(list).gridTemplateColumns.split(" ").length;
  }
});
const observe = (list: Element | ComponentPublicInstance | null) => list instanceof Element && observer.observe(list);
onBeforeUnmount(() => observer.disconnect());

/** With the number each offer has among those of its kind. */
const available = (k: PictureChoices) =>
  k.offers.map((offer, i) => ({ offer, number: i + 1 })).filter((o) => !broken.has(key(k.kind, o.offer.id)));
const visible = (k: PictureChoices) => {
  const all = available(k);
  // One place goes to "Automatisch".
  const first = Math.max(3, 2 * (columns[k.kind] ?? 4) - 1);
  return expanded.has(k.kind) ? all : all.filter((o, i) => i < first || o.offer.picked);
};
async function more(kind: PictureKind) {
  const before = new Set(root.value!.querySelectorAll(`.${kind}-kind .offers .tile`));
  expanded.add(kind);
  // The button is gone, so the focus goes to the first new picture.
  await nextTick();
  [...root.value!.querySelectorAll<HTMLElement>(`.${kind}-kind .offers .tile`)].find((t) => !before.has(t))?.focus();
}

const label = (kind: PictureKind, offer: PictureOffer, number: number) => {
  const at = position(kind, offer.id);
  const place = kinds[kind].limit > 1 && at >= 0 ? `, an Stelle ${at + 1}` : "";
  return `${kinds[kind].one} ${number} von ${offer.shop}${place}`;
};

const noSteamGrid = computed(() => !offers.value?.kinds.some((k) => k.offers.some((o) => o.shop === "SteamGridDB")));

const large = computed(() => {
  const shots = offers.value?.kinds.find((k) => k.kind === "screenshots");
  return shots ? available(shots).map((o) => ({ ...o.offer, name: `Gameplay-Bild ${o.number} von ${o.offer.shop}` })) : [];
});
const viewing = ref<number | null>(null);

async function apply() {
  applied.value = true;
  if (unanswered.value.length) return;
  if (!changed.value.length) return emit("cancel");
  const body: PictureChange = {};
  for (const k of changed.value) body[k.kind] = change(k)!;
  const replaced = changed.value.filter((k) => k.state === "unknown").map((k) => k.kind);
  if (replaced.length) body.replace = replaced;

  const trigger = document.activeElement as HTMLElement | null;
  await saving.run(async () => emit("saved", await api.setPictures(props.id, body)));
  // Disabling the buttons took the focus away.
  if (saving.error.value) {
    await nextTick();
    trigger?.focus();
  }
}
</script>

<template>
  <section ref="root" class="picture-picker" :aria-label="`Bilder von ${title}`" @keydown.esc="saving.busy.value || emit('cancel')">
    <h2 ref="heading" tabindex="-1">Bilder auswählen</h2>

    <p v-if="loading.busy.value" role="status">Angebote werden gesucht …</p>
    <template v-else-if="!offers">
      <p class="error" role="alert">{{ loading.error.value }}</p>
      <div class="actions">
        <button type="button" class="quiet" @click="load">Noch einmal versuchen</button>
        <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
      </div>
    </template>

    <fieldset v-else :disabled="saving.busy.value">
      <p v-if="offers.problem" class="problem" role="alert">{{ offers.problem }}</p>
      <section v-for="k in offers.kinds" :key="k.kind" :class="`${k.kind}-kind`">
        <h3>{{ kinds[k.kind].title }}</h3>
        <div class="now">
          <small>{{ k.current.some((a) => !broken.has(a)) ? "Jetzt" : "Jetzt: nichts" }}</small>
          <template v-for="(address, i) in k.current" :key="address">
            <img v-if="!broken.has(address)" :src="address" :alt="`Jetzt: ${kinds[k.kind].one} ${i + 1}`" loading="lazy" @error="broken.add(address)" />
          </template>
        </div>
        <p v-if="k.state === 'own'">{{ ownNote(k.kind) }}</p>
        <small v-if="kinds[k.kind].limit > 1 && k.state !== 'own' && available(k).length">
          Die Zahl zeigt die Reihenfolge, in der du wählst. Höchstens {{ kinds[k.kind].limit }} Bilder.
        </small>

        <p v-if="!available(k).length">Keine gefunden.</p>
        <ul v-if="available(k).length || k.isPicked" :ref="observe" class="offers" :data-kind="k.kind">
          <li>
            <button
              type="button"
              class="tile"
              :aria-pressed="choices[k.kind]!.auto"
              :aria-label="`Automatisch: ${kinds[k.kind].title}`"
              :disabled="k.state === 'own'"
              @click="automatic(k.kind)"
            >
              <span class="auto">Automatisch</span>
              <span class="caption">Archieve wählt</span>
            </button>
          </li>
          <li v-for="{ offer, number } in visible(k)" :key="offer.id">
            <button
              type="button"
              class="tile"
              :aria-pressed="position(k.kind, offer.id) >= 0"
              :aria-label="label(k.kind, offer, number)"
              :title="offer.title"
              :disabled="k.state === 'own' || (full(k.kind) && position(k.kind, offer.id) < 0)"
              @click="choose(k.kind, offer.id)"
            >
              <img :src="offer.preview" alt="" loading="lazy" decoding="async" @error="broken.add(key(k.kind, offer.id))" />
              <span class="caption">{{ offer.shop }}</span>
              <span v-if="kinds[k.kind].limit > 1 && position(k.kind, offer.id) >= 0" class="number" aria-hidden="true">
                {{ position(k.kind, offer.id) + 1 }}
              </span>
            </button>
            <button
              v-if="k.kind === 'screenshots'"
              type="button"
              class="quiet"
              :aria-label="`${kinds[k.kind].one} ${number} von ${offer.shop} groß ansehen`"
              @click="viewing = large.findIndex((o) => o.id === offer.id)"
            >
              Groß ansehen
            </button>
          </li>
        </ul>
        <div v-if="visible(k).length < available(k).length" class="actions">
          <button type="button" class="quiet" :aria-label="`Mehr anzeigen: ${kinds[k.kind].title}`" @click="more(k.kind)">
            Mehr anzeigen
          </button>
        </div>
        <label v-if="k.state === 'unknown' && change(k)" class="check">
          <input v-model="replace[k.kind]" type="checkbox" />
          {{ questions[k.kind] }}
        </label>
      </section>

      <small v-if="noSteamGrid">
        Mehr Auswahl gibt es mit einem Schlüssel für SteamGridDB. Wie du ihn einträgst, steht in der Anleitung unter „Cover“.
      </small>
      <p v-if="applied && unanswered.length" class="error" role="alert">
        Archieve weiß nicht, ob das, was im Ordner liegt, von dir ist. Setze den Haken bei
        {{ unanswered.map((k) => kinds[k.kind].title).join(", ") }} oder nimm die Wahl dort zurück.
      </p>
      <p v-if="saving.busy.value" role="status">Bilder werden geladen …</p>
      <p v-if="saving.error.value" class="error" role="alert">{{ saving.error.value }}</p>
      <div class="actions">
        <button type="button" @click="apply">Übernehmen</button>
        <button type="button" class="quiet" @click="emit('cancel')">Abbrechen</button>
      </div>
    </fieldset>

    <!-- Esc closes the large picture only, not the whole picker. -->
    <div v-if="viewing !== null && large[viewing]" @keydown.esc.stop>
      <MediaViewer v-model:index="viewing" :names="large.map((o) => o.name)" @close="viewing = null">
        <img :src="large[viewing]!.preview" :alt="large[viewing]!.name" />
      </MediaViewer>
    </div>
  </section>
</template>
