<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, useTemplateRef } from "vue";
import { api, ApiError, type Wish } from "../lib/api";
import { session } from "../lib/session";
import { loadWishNews } from "../lib/wishes";
import StatusNote from "../StatusNote.vue";
import WishRow from "../WishRow.vue";
import WishSearch from "../WishSearch.vue";

const props = defineProps<{
  /** In the administration: here wishes are decided. Otherwise everybody sees the same page. */
  admin?: boolean;
}>();

const wishes = ref<Wish[] | null>(null);
const error = ref("");
/** Wishes with a decision that was new when the page showed it. */
const fresh = reactive(new Set<string>());

// Only the answer of the newest request counts.
let loads = 0;
async function refresh() {
  const number = ++loads;
  try {
    const list = await api.wishes();
    if (number !== loads) return;
    wishes.value = list;
    error.value = "";
    // The own news stay on the page for everybody.
    const unseen = props.admin ? [] : list.filter((w) => w.isNew);
    if (!unseen.length) return;
    unseen.forEach((w) => fresh.add(w.id));
    await api.seeWishes();
    await loadWishNews();
  } catch (e) {
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    else if (!wishes.value) error.value = e.message;
  }
}

onMounted(async () => {
  await refresh();
  if (!props.admin || !wishes.value) return;
  try {
    await api.loadWishPrices();
  } catch (e) {
    // The old prices stay.
    if (!(e instanceof ApiError)) throw e;
    if (e.status === 401) session.user = null;
    return;
  }
  await refresh();
});

const sections = computed(() => {
  const list = wishes.value ?? [];
  // A game that is only waiting to be released asks for no decision about the wish.
  const doubtful = (w: Wish) => !!w.suggestion && !w.suggestion.isWaiting;
  const decided = (state: Wish["state"]) => list.filter((w) => w.state === state && !doubtful(w));
  const all = props.admin
    ? [
        { title: "Zu entscheiden", wishes: list.filter((w) => w.state === "open" || doubtful(w)) },
        { title: "Angenommen", wishes: decided("accepted") },
        { title: "Abgelehnt", wishes: decided("declined") },
        { title: "Erledigt", wishes: decided("done") },
      ]
    : [
        { title: "Deine Wünsche", wishes: list.filter((w) => w.isMine) },
        { title: "Wünsche der anderen", wishes: list.filter((w) => !w.isMine && (w.state === "open" || w.state === "accepted")) },
      ];
  return all.filter((s) => s.wishes.length);
});

function put(wish: Wish) {
  const list = wishes.value;
  if (!list) return;
  const index = list.findIndex((w) => w.id === wish.id);
  if (index < 0) list.unshift(wish);
  else list[index] = wish;
}

async function added(wish: Wish) {
  put(wish);
  await Promise.all([refresh(), loadWishNews()]);
}

const heading = useTemplateRef("heading");

/** A changed row may move to another list or vanish. The focus goes with it, or to its neighbour. */
async function changed(id: string, result?: Wish | null) {
  const order = sections.value.flatMap((s) => s.wishes.map((w) => w.id));
  const index = order.indexOf(id);
  const neighbours = [id, ...order.slice(index + 1), ...order.slice(0, index).reverse()];
  const row = document.getElementById(`wish-${id}`);
  const inRow = () => document.activeElement === document.body || !!row?.contains(document.activeElement);
  const here = inRow();

  if (result) put(result);
  else if (result === null) wishes.value = wishes.value!.filter((w) => w.id !== id);
  await Promise.all([refresh(), loadWishNews()]);
  await nextTick();

  if (!here || !(inRow() || document.getElementById(`wish-${id}`)?.contains(document.activeElement))) return;
  const next = neighbours.map((n) => document.getElementById(`wish-${n}`)).find(Boolean);
  (next ?? heading.value)?.focus();
}
</script>

<template>
  <main class="page">
    <h1 ref="heading" tabindex="-1">Wünsche</h1>
    <p v-if="admin">Hier entscheidest du. Wünschen können sich alle weiterhin über „Wünsche“ neben der Bibliothek etwas.</p>
    <template v-else>
      <p>Dir fehlt ein Spiel? Such es bei Steam oder GOG und wünsch es dir.</p>
      <WishSearch :wishes="wishes" :added="added" />
    </template>
    <StatusNote v-if="error" kind="error" large>{{ error }}</StatusNote>
    <StatusNote v-else-if="!wishes" kind="loading" large>Wird geladen …</StatusNote>
    <template v-else>
      <section v-for="section in sections" :key="section.title">
        <h2>{{ section.title }}</h2>
        <ul class="matches">
          <WishRow
            v-for="wish in section.wishes"
            :key="wish.id"
            :wish="wish"
            :admin="admin"
            :fresh="fresh.has(wish.id)"
            :changed="changed"
          />
        </ul>
      </section>
      <StatusNote v-if="!sections.length" kind="empty" icon="star" title="Noch keine Wünsche">
        {{ admin ? "Sobald sich jemand ein Spiel wünscht, entscheidest du hier darüber." : "Such oben nach einem Spiel und wünsch es dir." }}
      </StatusNote>
    </template>
  </main>
</template>
