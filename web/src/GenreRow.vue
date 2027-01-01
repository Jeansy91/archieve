<script setup lang="ts">
import { onActivated, ref } from "vue";
import MediaIcon from "./MediaIcon.vue";
import { useSideways } from "./lib/sideways";

defineProps<{
  genres: string[];
  counts: Map<string, number>;
  /** How many games "Alle" would show. */
  all: number;
  /** Empty for all genres. */
  chosen: string;
}>();
const emit = defineEmits<{ choose: [genre: string] }>();

const row = ref<HTMLDivElement | null>(null);
const arrows = ref<HTMLDivElement | null>(null);
const { before, after, overflow, update, turn } = useSideways(row, arrows, squeeze);

/** tan(8deg), the lean of the buttons and of the edges where the row is cut. */
const lean = 0.1405;

/**
 * A genre that reaches past a cut edge is squeezed, so that its border runs along the cut.
 * All edges lean alike, so comparing them at half height is enough.
 */
function squeeze() {
  const box = row.value!.getBoundingClientRect();
  const half = (box.height * lean) / 2;
  // Half a pixel more, so that smoothing the slanted clip does not thin out the border.
  const start = before.value ? box.left + half + 0.5 : -Infinity;
  const end = after.value ? box.right - half - 0.5 : Infinity;
  // As `inset` of the plane in style.css.
  const inset = 0.2 * parseFloat(getComputedStyle(document.documentElement).fontSize);
  // Everything is read before anything is written, so that the page is laid out only once.
  const measured = Array.from(row.value!.children as HTMLCollectionOf<HTMLElement>, (button) => ({
    button,
    rect: button.getBoundingClientRect(),
  }));
  for (const { button, rect } of measured) {
    const width = rect.width - 2 * inset;
    const left = Math.min(width, Math.max(0, start - rect.left - inset));
    const right = Math.min(width, Math.max(0, rect.right - inset - end));
    button.style.setProperty("--cut-left", `${left}px`);
    button.style.setProperty("--cut-right", `${right}px`);
    // The label ends just inside the border. A side that is not cut does not clip it.
    button.style.setProperty("--label-left", left ? `${inset + left + 3}px` : "-1rem");
    button.style.setProperty("--label-right", right ? `${inset + right + 3}px` : "-1rem");
    button.toggleAttribute("data-cut", left > 0 || right > 0);
    const rest = left || right ? width - left - right : Infinity;
    // Too narrow for a letter, then too narrow to be more than two lines touching.
    button.toggleAttribute("data-narrow", rest < 20);
    button.toggleAttribute("data-gone", rest < 8);
  }
}

/** Not scrollIntoView, which would move the page as well. */
function show(element: Element, behavior?: ScrollBehavior) {
  const button = element.getBoundingClientRect();
  const box = row.value!.getBoundingClientRect();
  const room = parseFloat(getComputedStyle(row.value!).scrollPaddingLeft);
  const left = Math.min(0, button.left - box.left - room) || Math.max(0, button.right - box.right + room);
  if (left) row.value!.scrollBy({ left, behavior });
}
function choose(genre: string, event: MouseEvent) {
  emit("choose", genre);
  show(event.currentTarget as Element);
}
/** For the keyboard: the browser may leave a button where the slanted cut takes a part of its outline. */
function focused(event: FocusEvent) {
  const button = event.target as Element;
  if (button.matches(":focus-visible")) show(button);
}
// The browser forgets how far the row was scrolled while another page is open.
onActivated(() => {
  const chosen = row.value?.querySelector('[aria-pressed="true"]');
  if (chosen) show(chosen, "instant");
});
</script>

<template>
  <div class="filters" role="group" aria-label="Genre">
    <!-- Stays in place while the genres scroll by. -->
    <button class="quiet" :aria-pressed="!chosen" @click="emit('choose', '')">Alle {{ all }}</button>
    <div ref="row" class="genres" :class="{ before, after }" @scroll.passive="update" @focusin="focused">
      <button v-for="name in genres" :key="name" class="quiet" :aria-pressed="chosen === name" @click="choose(name, $event)">
        <span>{{ name }} {{ counts.get(name) ?? 0 }}</span>
      </button>
    </div>
    <div v-if="overflow" ref="arrows" class="turn">
      <button class="quiet" :disabled="!before" aria-label="Vorherige Genres" @click="turn(-1)"><MediaIcon name="back" /></button>
      <button class="quiet" :disabled="!after" aria-label="Weitere Genres" @click="turn(1)"><MediaIcon name="forward" /></button>
    </div>
  </div>
</template>
