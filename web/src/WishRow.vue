<script setup lang="ts">
import { computed, nextTick, ref, useTemplateRef } from "vue";
import GamePicture from "./GamePicture.vue";
import StatusNote from "./StatusNote.vue";
import { formatDate, useAction } from "./lib/action";
import { api, type Wish, type WishPrice, type WishState } from "./lib/api";

const props = defineProps<{
  wish: Wish;
  /** Shown in the administration, with what decides it. */
  admin?: boolean;
  /** An unseen decision. Stays marked while the page is open. */
  fresh: boolean;
  /** Called after a change, with the new state of the wish, or null if an admin deleted it. */
  changed: (id: string, result?: Wish | null) => Promise<void>;
}>();

const { busy, error, run } = useAction();

/** The question that is open below the row. */
const asking = ref<"decline" | "delete" | null>(null);
const reason = ref("");

const root = useTemplateRef("root");
const focus = async (selector: string) => {
  await nextTick();
  root.value?.querySelector<HTMLElement>(selector)?.focus();
};

function ask(question: "decline" | "delete") {
  asking.value = question;
  reason.value = "";
  error.value = "";
  focus(question === "decline" ? ".more input" : ".more button.quiet");
}

function cancel() {
  const question = asking.value;
  if (!question || busy.value) return;
  asking.value = null;
  focus(`[data-ask="${question}"]`);
}

async function act(work: () => Promise<Wish | null | void>) {
  const trigger = document.activeElement as HTMLElement | null;
  await run(async () => {
    const result = await work();
    asking.value = null;
    await props.changed(props.wish.id, result === undefined ? undefined : result);
  });
  // Disabling the buttons took the focus away.
  if (error.value) {
    await nextTick();
    trigger?.focus();
  }
}

const set = (state: WishState, more?: { reason?: string; gameId?: string }) =>
  act(() => api.setWish(props.wish.id, { state, ...more }));
const decline = () => set("declined", reason.value.trim() ? { reason: reason.value.trim() } : {});
const remove = () =>
  act(async () => {
    await api.deleteWish(props.wish.id);
    return null;
  });
const withdraw = () => act(() => api.removeOwnWish(props.wish.id));
const notThis = () => act(() => api.notWishedGame(props.wish.id, props.wish.suggestion!.id));

const join = () => act(() => api.addWish(props.wish.source));

const isRunning = computed(() => props.wish.state === "open" || props.wish.state === "accepted");

function priceText(price: WishPrice | null) {
  if (!price || price.cents === null) return "Kein Preis bekannt";
  if (price.cents === 0) return "Kostenlos";
  const amount = price.cents / 100;
  let text: string;
  try {
    text = new Intl.NumberFormat("de-DE", { style: "currency", currency: price.currency ?? "" }).format(amount);
  } catch {
    // Not a currency code.
    text = [amount.toLocaleString("de-DE", { minimumFractionDigits: 2 }), price.currency].filter(Boolean).join(" ");
  }
  return `${text}, Stand ${formatDate(price.checkedAt)}`;
}

const label = (action: string) => `${action}: ${props.wish.title}`;
</script>

<template>
  <li :id="`wish-${wish.id}`" ref="root" tabindex="-1" @keydown.esc="cancel">
    <div class="cover"><GamePicture :game="wish" /></div>
    <div class="name">
      <strong>
        {{ wish.title }}
        <span v-if="fresh" class="tag">Neu</span>
        <span v-if="admin && wish.isMine" class="tag">Von dir</span>
      </strong>
      <small>
        <template v-if="wish.year">{{ wish.year }}, </template>
        <a :href="wish.address" target="_blank" rel="noopener noreferrer" :aria-label="`${wish.title} bei ${wish.shop} ansehen`">{{ wish.shop }}</a>
      </small>
      <span v-if="wish.state === 'open'">Noch offen</span>
      <span v-else-if="wish.state === 'accepted'">Angenommen</span>
      <span v-else-if="wish.state === 'declined'">Abgelehnt<template v-if="wish.reason">: {{ wish.reason }}</template></span>
      <RouterLink v-else-if="wish.game" :to="{ name: 'game', params: { id: wish.game.id } }">Jetzt in der Bibliothek</RouterLink>
      <span v-else>Erledigt</span>
      <template v-if="admin">
        <small v-if="wish.users?.length">Gewünscht von {{ wish.users.join(", ") }}</small>
        <small>{{ priceText(wish.price) }}</small>
      </template>
      <small v-else-if="isRunning && wish.count > 1">{{ wish.count }} Leute wünschen sich das</small>
    </div>

    <div class="actions">
      <template v-if="admin">
        <button v-if="wish.state === 'open'" type="button" class="quiet" :disabled="busy" :aria-label="label('Annehmen')" @click="set('accepted')">
          Annehmen
        </button>
        <button v-if="wish.state === 'accepted'" type="button" class="quiet" :disabled="busy" :aria-label="label('Abhaken')" @click="set('done')">
          Abhaken
        </button>
        <button v-if="isRunning" type="button" class="quiet" data-ask="decline" :disabled="busy" :aria-label="label('Ablehnen')" @click="ask('decline')">
          Ablehnen
        </button>
        <button v-if="wish.state === 'declined'" type="button" class="quiet" :disabled="busy" :aria-label="label('Doch annehmen')" @click="set('accepted')">
          Doch annehmen
        </button>
        <button v-if="wish.state === 'done'" type="button" class="quiet" :disabled="busy" :aria-label="label('Wieder öffnen')" @click="set('open')">
          Wieder öffnen
        </button>
        <button v-if="!isRunning" type="button" class="quiet" data-ask="delete" :disabled="busy" :aria-label="label('Löschen')" @click="ask('delete')">
          Löschen
        </button>
      </template>
      <button v-if="wish.isMine" type="button" class="quiet" :disabled="busy" :aria-label="label(isRunning ? 'Zurückziehen' : 'Entfernen')" @click="withdraw">
        {{ isRunning ? "Zurückziehen" : "Entfernen" }}
      </button>
      <button v-else-if="!admin && isRunning" type="button" class="quiet" :disabled="busy" :aria-label="label('Mir auch')" @click="join">
        Mir auch
      </button>
    </div>

    <div v-if="admin && wish.suggestion?.isWaiting" class="more doubt">
      <p>
        „<RouterLink :to="{ name: 'admin-game', params: { id: wish.suggestion.id } }">{{ wish.suggestion.title }}</RouterLink>“
        liegt schon im Spieleordner. Der Wunsch erledigt sich, sobald du es freigibst.
      </p>
    </div>

    <div v-else-if="admin && wish.suggestion" class="more doubt">
      <p>
        Ist das „<RouterLink :to="{ name: 'game', params: { id: wish.suggestion.id } }">{{ wish.suggestion.title }}<template v-if="wish.suggestion.year"> ({{ wish.suggestion.year }})</template></RouterLink>“?
      </p>
      <div class="actions">
        <button type="button" class="quiet" :disabled="busy" :aria-label="label('Ja, erledigt')" @click="set('done', { gameId: wish.suggestion.id })">
          Ja, erledigt
        </button>
        <button type="button" class="quiet" :disabled="busy" :aria-label="label('Nein, anderes Spiel')" @click="notThis">
          Nein, anderes Spiel
        </button>
      </div>
    </div>

    <form v-if="admin && asking === 'decline' && isRunning" class="more" @submit.prevent="decline">
      <label>
        <span>Begründung <small>(freiwillig)</small></span>
        <input v-model="reason" maxlength="300" :disabled="busy" />
      </label>
      <div class="actions">
        <button class="quiet" :disabled="busy" :aria-label="label('Ablehnen')">Ablehnen</button>
        <button type="button" class="quiet" :disabled="busy" @click="cancel">Abbrechen</button>
      </div>
    </form>
    <div v-if="admin && asking === 'delete' && !isRunning" class="more actions">
      <button type="button" class="danger" :disabled="busy" :aria-label="label('Endgültig löschen')" @click="remove">
        Endgültig löschen
      </button>
      <button type="button" class="quiet" :disabled="busy" @click="cancel">Abbrechen</button>
    </div>
    <StatusNote v-if="error" class="more" kind="error">{{ error }}</StatusNote>
  </li>
</template>
