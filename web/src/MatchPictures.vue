<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, reactive, ref, useTemplateRef, type ComponentPublicInstance } from "vue";
import MediaIcon from "./MediaIcon.vue";
import MediaViewer from "./MediaViewer.vue";
import ShopIcon, { hasShopIcon } from "./ShopIcon.vue";
import StatusNote from "./StatusNote.vue";
import type { PictureKind } from "./lib/api";
import { pictureKindList, type PictureOffer } from "./lib/matching";

/** The offers for one kind of picture, and what is chosen of them. */
const props = defineProps<{
  kind: PictureKind;
  offers: Map<string, PictureOffer>;
  /** All ids chosen by hand, also those that do not count at the moment. */
  selected: string[];
  /** Those that count, in their order. */
  chosen: string[];
  /** The user's own picture is in the folder. */
  own: boolean;
  loading: boolean;
}>();
const emit = defineEmits<{ select: [ids: string[]] }>();

const { title, limit } = pictureKindList.find((k) => k.kind === props.kind)!;
const one = props.kind === "screenshots" ? "Gameplay-Bild" : title;

/** Previews that cannot be shown. */
const broken = reactive(new Set<string>());
/** With the number each offer has among those of this kind. */
const available = computed(() =>
  [...props.offers.values()].map((offer, i) => ({ offer, number: i + 1 })).filter((o) => !broken.has(o.offer.preview)),
);

const shops = computed(() => {
  const there = new Set(available.value.map((o) => o.offer.shop));
  return (["Steam", "GOG", "IGDB", "SteamGridDB"] as const).filter((s) => there.has(s));
});
const filter = ref("");
const shop = computed(() => (shops.value.some((s) => s === filter.value) ? filter.value : ""));
const filtered = computed(() => available.value.filter((o) => !shop.value || o.offer.shop === shop.value));

// About two rows at first, so the number of columns matters.
const columns = ref(4);
const observer = new ResizeObserver(([entry]) => {
  columns.value = getComputedStyle(entry!.target).gridTemplateColumns.split(" ").length;
});
const observe = (list: Element | ComponentPublicInstance | null) => list instanceof Element && observer.observe(list);
onBeforeUnmount(() => observer.disconnect());
const expanded = ref(false);
const visible = computed(() =>
  expanded.value ? filtered.value : filtered.value.filter((o, i) => i < 2 * columns.value || props.chosen.includes(o.offer.id)),
);

const root = useTemplateRef("root");
const find = <T extends HTMLElement>(selector: string) => root.value?.querySelector<T>(selector);

async function more() {
  const before = new Set(root.value!.querySelectorAll(".offers .tile"));
  expanded.value = true;
  // The button is gone, so the focus goes to the first new picture.
  await nextTick();
  [...root.value!.querySelectorAll<HTMLElement>(".offers .tile")].find((t) => !before.has(t))?.focus();
}

const full = computed(() => limit > 1 && props.chosen.length >= limit);
function choose(id: string) {
  const rest = props.selected.filter((x) => x !== id);
  if (props.chosen.includes(id)) emit("select", rest);
  else emit("select", limit === 1 ? [id] : [...rest, id]);
}

async function move(index: number, by: number) {
  const order = [...props.chosen];
  const id = order[index]!;
  [order[index], order[index + by]] = [order[index + by]!, order[index]!];
  // What does not count at the moment keeps its place.
  let next = 0;
  emit("select", props.selected.map((x) => (props.chosen.includes(x) ? order[next++]! : x)));
  await nextTick();
  // The picture moved, and at an end its button is disabled.
  const at = `.arranged [data-id="${CSS.escape(id)}"]`;
  (find(`${at} [data-by="${by}"]:enabled`) ?? find(`${at} button:enabled`))?.focus();
}

async function remove(index: number) {
  choose(props.chosen[index]!);
  await nextTick();
  const buttons = root.value!.querySelectorAll<HTMLElement>(".arranged [data-remove]");
  (buttons[Math.min(index, buttons.length - 1)] ?? find(".auto-choice button"))?.focus();
}

const viewing = ref<number | null>(null);
const name = (o: { offer: PictureOffer; number: number }) => `${one} ${o.number} von ${o.offer.shop}`;
const label = (o: { offer: PictureOffer; number: number }) => {
  const at = props.chosen.indexOf(o.offer.id);
  return limit > 1 && at >= 0 ? `${name(o)}, an Stelle ${at + 1}` : name(o);
};
</script>

<template>
  <div ref="root" class="match-pictures">
    <p v-if="own">
      {{
        kind === "screenshots"
          ? "Im Ordner liegen eigene Bilder. Archieve ersetzt sie nicht."
          : "Im Ordner liegt ein eigenes Bild. Archieve ersetzt es nicht."
      }}
    </p>
    <div class="actions choice auto-choice">
      <button type="button" class="quiet" :aria-pressed="!chosen.length" :disabled="own" @click="emit('select', [])">
        Archieve wählen lassen
      </button>
    </div>

    <template v-if="kind === 'screenshots' && chosen.length && !own">
      <h3>Deine Reihenfolge</h3>
      <ul class="arranged">
        <li v-for="(id, i) in chosen" :key="id" :data-id="id">
          <img v-if="offers.get(id)" :src="offers.get(id)!.preview" alt="" />
          <span v-else class="no-picture">Bild</span>
          <span class="number" aria-hidden="true">{{ i + 1 }}</span>
          <div>
            <button type="button" class="icon" data-by="-1" :disabled="!i" :aria-label="`Bild ${i + 1} nach vorn`" @click="move(i, -1)">
              <MediaIcon name="back" />
            </button>
            <button type="button" class="icon" data-remove :aria-label="`Bild ${i + 1} entfernen`" @click="remove(i)">
              <MediaIcon name="close" />
            </button>
            <button
              type="button"
              class="icon"
              data-by="1"
              :disabled="i === chosen.length - 1"
              :aria-label="`Bild ${i + 1} nach hinten`"
              @click="move(i, 1)"
            >
              <MediaIcon name="forward" />
            </button>
          </div>
        </li>
      </ul>
    </template>

    <div class="offer-filter">
      <h3>Angebote</h3>
      <div v-if="shops.length > 1" class="actions choice" role="group" aria-label="Angebote von">
        <button
          v-for="s in ['', ...shops]"
          :key="s"
          type="button"
          class="quiet"
          :aria-pressed="shop === s"
          :aria-label="hasShopIcon(s) ? s : undefined"
          :title="hasShopIcon(s) ? s : undefined"
          @click="filter = s"
        >
          <ShopIcon v-if="hasShopIcon(s)" :name="s" />
          <template v-else>{{ s || "Alle" }}</template>
        </button>
      </div>
    </div>
    <small v-if="limit > 1 && available.length && !own">Die Zahl zeigt die Reihenfolge, in der du wählst. Höchstens {{ limit }} Bilder.</small>
    <StatusNote v-if="!available.length" :kind="loading ? 'loading' : 'empty'" icon="search" role="status">
      {{ loading ? "Angebote werden gesucht …" : "Keine gefunden." }}
    </StatusNote>
    <ul v-else :ref="observe" class="offers" :data-kind="kind">
      <li v-for="o in visible" :key="o.offer.id">
        <button
          type="button"
          class="tile"
          :aria-pressed="chosen.includes(o.offer.id)"
          :aria-label="label(o)"
          :title="o.offer.title"
          :disabled="own || (full && !chosen.includes(o.offer.id))"
          @click="choose(o.offer.id)"
        >
          <img :src="o.offer.preview" alt="" loading="lazy" decoding="async" @error="broken.add(o.offer.preview)" />
          <span class="caption">
            <ShopIcon v-if="hasShopIcon(o.offer.shop)" :name="o.offer.shop" labelled />
            <template v-else>{{ o.offer.shop }}</template>
          </span>
          <span v-if="limit > 1 && chosen.includes(o.offer.id)" class="number" aria-hidden="true">
            {{ chosen.indexOf(o.offer.id) + 1 }}
          </span>
        </button>
        <button
          v-if="kind !== 'logo'"
          type="button"
          class="zoom"
          :aria-label="`${name(o)} groß ansehen`"
          @click="viewing = filtered.findIndex((f) => f.offer.id === o.offer.id)"
        >
          <svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="10" cy="10" r="6" /><path d="m15 15 6 6" /></svg>
        </button>
      </li>
    </ul>
    <div v-if="visible.length < filtered.length" class="actions">
      <button type="button" class="quiet" :aria-label="`Mehr anzeigen: ${title}`" @click="more">Mehr anzeigen</button>
    </div>

    <MediaViewer v-if="viewing !== null && filtered[viewing]" v-model:index="viewing" :names="filtered.map(name)" @close="viewing = null">
      <img :src="filtered[viewing]!.offer.preview" :alt="name(filtered[viewing]!)" />
    </MediaViewer>
  </div>
</template>
