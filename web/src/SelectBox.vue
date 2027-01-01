<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, useId, useTemplateRef, watch } from "vue";
import MediaIcon from "./MediaIcon.vue";

/** A drop-down of our own. Editable, it also takes any text and the options are only suggestions. */
const props = defineProps<{
  id: string;
  options: { value: string; label: string; hint?: string }[];
  editable?: boolean;
  required?: boolean;
  placeholder?: string;
}>();
const model = defineModel<string>({ required: true });

const uid = useId();
const root = useTemplateRef("root");
const trigger = useTemplateRef("trigger");
const arrow = useTemplateRef("arrow");
const list = useTemplateRef("list");
const open = ref(false);
/** Only typing filters, a value that is already there does not. */
const typed = ref(false);
const active = ref(-1);
const name = ref("");

const shown = computed(() => {
  if (!typed.value) return props.options;
  // Windows users type paths with "\".
  const plain = (text: string) => text.toLowerCase().replaceAll("\\", "/");
  const search = plain(model.value);
  return props.options.filter((option) => plain(option.label).includes(search));
});
const expanded = computed(() => open.value && shown.value.length > 0);
const label = computed(() => props.options.find((option) => option.value === model.value)?.label ?? model.value);

const aria = computed(() => ({
  role: "combobox",
  "aria-haspopup": "listbox" as const,
  "aria-expanded": expanded.value,
  "aria-controls": expanded.value ? `${uid}-list` : undefined,
  "aria-activedescendant": expanded.value && shown.value[active.value] ? `${uid}-${active.value}` : undefined,
}));

async function activate(index: number) {
  active.value = index;
  await nextTick();
  const item = list.value?.children[index] as HTMLElement | undefined;
  if (!item || !list.value) return;
  // Not scrollIntoView, which would move the page as well.
  const end = item.offsetTop + item.offsetHeight - list.value.clientHeight;
  list.value.scrollTop = Math.max(end, Math.min(list.value.scrollTop, item.offsetTop));
}

/** Without this, a list at the lower edge or behind the keyboard of a phone would open unseen. */
const reveal = () => list.value?.scrollIntoView({ block: "nearest" });

async function show() {
  if (!props.options.length) return;
  typed.value = false;
  open.value = true;
  name.value = trigger.value?.labels?.[0]?.textContent?.trim() ?? "";
  await activate(props.options.findIndex((option) => option.value === model.value));
  reveal();
}
const close = () => (open.value = false);
watch(
  () => props.options.length,
  (count) => count || close(),
);

function set(value: string) {
  if (value !== model.value) model.value = value;
}

function type(event: Event) {
  set((event.target as HTMLInputElement).value);
  typed.value = true;
  open.value = props.options.length > 0;
  active.value = -1;
}

// Safari does not focus a button that is tapped, so the clicks do it themselves.
function clickTrigger() {
  trigger.value?.focus();
  if (expanded.value) close();
  else show();
}
function clickArrow() {
  arrow.value?.focus();
  if (expanded.value) close();
  else show();
}
function clickInput() {
  if (!expanded.value) show();
}
function pick(value: string) {
  set(value);
  close();
  // Away from the text field, so that the keyboard of a phone closes.
  (props.editable ? arrow.value : trigger.value)?.focus();
}

function keys(event: KeyboardEvent) {
  const { key } = event;
  if (event.isComposing || event.altKey || event.ctrlKey || event.metaKey) return;
  const count = props.options.length;
  const current = expanded.value ? shown.value[active.value] : undefined;

  if (key === "Tab") return void close();
  if (key === "Escape") {
    if (expanded.value) event.preventDefault();
    return void close();
  }
  if (key === "Enter" || (key === " " && !props.editable)) {
    if (current) {
      set(current.value);
      close();
    } else if (key === " ") show();
    else return void close();
  } else if (key === "ArrowDown" || key === "ArrowUp") {
    if (!count || (props.editable && event.shiftKey)) return;
    const step = key === "ArrowDown" ? 1 : -1;
    const edge = step === 1 ? 0 : -1;
    if (!expanded.value) {
      show();
      if (active.value < 0) activate((count + edge) % count);
    } else {
      const length = shown.value.length;
      activate((active.value < 0 ? length + edge : active.value + step + length) % length);
    }
  } else if (props.editable || !count) {
    return;
  } else if (key === "Home" || key === "End") {
    if (!expanded.value) show();
    activate(key === "Home" ? 0 : count - 1);
  } else if (key.length === 1) {
    if (!expanded.value) show();
    const from = active.value + 1;
    const found = [...Array(count).keys()]
      .map((i) => (from + i) % count)
      .find((i) => props.options[i]!.label.toLowerCase().startsWith(key.toLowerCase()));
    if (found !== undefined) activate(found);
  } else return;
  event.preventDefault();
}

function left(event: FocusEvent) {
  if (!root.value?.contains(event.relatedTarget as Node | null)) close();
}
function outside(event: PointerEvent) {
  if (!root.value?.contains(event.target as Node)) close();
}
onMounted(() => {
  document.addEventListener("pointerdown", outside);
  window.visualViewport?.addEventListener("resize", reveal);
});
onUnmounted(() => {
  document.removeEventListener("pointerdown", outside);
  window.visualViewport?.removeEventListener("resize", reveal);
});
</script>

<template>
  <div ref="root" class="select-box" @keydown="keys" @focusout="left">
    <template v-if="editable">
      <input
        :id="id"
        ref="trigger"
        v-bind="aria"
        :value="model"
        :required="required"
        :placeholder="placeholder"
        autocapitalize="off"
        aria-autocomplete="list"
        autocomplete="off"
        spellcheck="false"
        @input="type"
        @click="clickInput"
      />
      <button
        v-if="options.length"
        ref="arrow"
        type="button"
        class="arrow"
        tabindex="-1"
        aria-label="Auswahl zeigen"
        @mousedown.prevent
        @click="clickArrow"
      >
        <MediaIcon name="chevron" />
      </button>
    </template>
    <!-- Space is handled on keydown; without the keyup some browsers click as well. -->
    <button
      v-else
      :id="id"
      ref="trigger"
      v-bind="aria"
      type="button"
      class="trigger"
      :aria-required="required || undefined"
      @mousedown.prevent
      @click="clickTrigger"
      @keyup.space.prevent
    >
      <span>{{ label }}</span>
      <MediaIcon name="chevron" />
    </button>
    <!-- A click must not take the focus away before it counts. -->
    <ul v-if="expanded" :id="`${uid}-list`" ref="list" role="listbox" tabindex="-1" :aria-label="name" @mousedown.prevent>
      <li
        v-for="(option, i) in shown"
        :id="`${uid}-${i}`"
        :key="option.value"
        role="option"
        :class="{ active: i === active }"
        :aria-selected="option.value === model"
        @click="pick(option.value)"
      >
        {{ option.label }}
        <small v-if="option.hint">{{ option.hint }}</small>
      </li>
    </ul>
  </div>
</template>
