<script setup lang="ts">
import { computed, nextTick, onMounted, ref, useTemplateRef } from "vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client, type Downloads } from "./lib/client";

/** Bytes per second in one MB/s. */
const MB = 1_000_000;
const format = new Intl.NumberFormat("de-DE", { maximumFractionDigits: 6 });
const invalidText = "Gib eine Geschwindigkeit zwischen 0,1 und 10.000 MB/s ein, oder lass das Feld leer.";

/** As the client has them saved. Null as long as it has not answered. */
const saved = ref<Downloads | null>(null);
const text = ref("");
const asText = (limit: number | null) => (limit === null ? "" : format.format(limit / MB));

/**
 * The typed limit in bytes per second: null for unlimited, undefined if it is none. Comma and point both separate
 * decimals, but a point before groups of three digits separates thousands, as in German.
 */
function parse(value: string) {
  let number = value.trim();
  if (!number) return null;
  if (/^[1-9]\d{0,2}(\.\d{3})+(,\d+)?$/.test(number)) number = number.replaceAll(".", "");
  number = number.replace(",", ".");
  if (!/^\d*\.?\d+$/.test(number)) return undefined;
  const bytes = Math.round(Number(number) * MB);
  return bytes >= 100_000 && bytes <= 10_000 * MB ? bytes : undefined;
}

const typed = computed(() => parse(text.value));
const changed = computed(() => !!saved.value && typed.value !== saved.value.limit);
const conversion = computed(() =>
  typed.value ? `${format.format(typed.value / MB)} MB/s sind ${format.format((typed.value * 8) / MB)} Mbit/s.` : "",
);

const form = useAction();
const toggled = useAction();
const busy = computed(() => form.busy.value || toggled.busy.value);
const invalid = ref(false);
const done = ref(false);

const load = async () => {
  saved.value = await told(client.downloads());
};
onMounted(() =>
  toggled.run(async () => {
    await load();
    text.value = asText(saved.value!.limit);
  }),
);

/** Both controls send all settings, so each one takes the other's from what is saved. */
async function store(settings: Downloads) {
  try {
    await told(client.setDownloads(settings));
  } finally {
    await load();
  }
}

function typing() {
  done.value = invalid.value = false;
  form.error.value = "";
}

const input = useTemplateRef("input");
const button = useTemplateRef("button");
async function save() {
  if (busy.value || !saved.value) return;
  typing();
  toggled.error.value = "";
  const limit = typed.value;
  if (limit === undefined) {
    invalid.value = true;
    return;
  }
  await form.run(async () => {
    await store({ ...saved.value!, limit });
    text.value = asText(saved.value!.limit);
    done.value = true;
  });
  // The button is disabled now and cannot keep the focus.
  await nextTick();
  if (document.activeElement === document.body || document.activeElement === button.value) input.value?.focus();
}

function toggle() {
  form.error.value = "";
  void toggled.run(() => store({ ...saved.value!, pauseWhilePlaying: !saved.value!.pauseWhilePlaying }));
}
</script>

<template>
  <section class="card">
    <h2>Downloads</h2>
    <form novalidate @submit.prevent="save">
      <div class="field">
        <label for="download-limit">Höchstgeschwindigkeit in MB/s</label>
        <input
          id="download-limit"
          ref="input"
          v-model="text"
          type="text"
          inputmode="decimal"
          autocomplete="off"
          placeholder="Unbegrenzt"
          aria-describedby="download-limit-help"
          :aria-invalid="invalid"
          :disabled="!saved"
          :readonly="form.busy.value"
          @input="typing"
        />
        <small id="download-limit-help">Leer heißt unbegrenzt. {{ conversion }}</small>
      </div>
      <StatusNote v-if="invalid" kind="error">{{ invalidText }}</StatusNote>
      <StatusNote v-if="form.error.value" kind="error">{{ form.error.value }}</StatusNote>
      <StatusNote v-if="done" kind="success">Gespeichert. Gilt sofort, auch für laufende Downloads.</StatusNote>
      <button ref="button" :disabled="busy || !changed">Speichern</button>
    </form>
    <div class="switch">
      <button
        type="button"
        role="switch"
        aria-labelledby="pause-title"
        aria-describedby="pause-text"
        :aria-checked="!!saved?.pauseWhilePlaying"
        :disabled="busy || !saved"
        @click="toggle"
      />
      <div>
        <h3 id="pause-title">Keine Downloads, während Spiele laufen</h3>
        <p id="pause-text">Startest du ein Spiel mit Archieve, pausieren alle Downloads und laufen danach von selbst weiter.</p>
      </div>
    </div>
    <StatusNote v-if="toggled.error.value" kind="error">{{ toggled.error.value }}</StatusNote>
  </section>
</template>
