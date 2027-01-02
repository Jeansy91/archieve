<script lang="ts">
import type { PackSettings } from "./lib/api";

/** Why these settings cannot be saved, or "". */
export function packProblem({ wordSize, threads }: PackSettings) {
  const within = (n: number, from: number, to: number) => Number.isInteger(n) && n >= from && n <= to;
  if (!within(wordSize, 5, 273)) return "Die Wortgröße muss eine ganze Zahl von 5 bis 273 sein.";
  if (!within(threads, 1, 64)) return "Threads muss eine ganze Zahl von 1 bis 64 sein.";
  return "";
}
</script>

<script setup lang="ts">
import { computed } from "vue";
import SelectBox from "./SelectBox.vue";
import StatusNote from "./StatusNote.vue";

const props = defineProps<{ memory: number | null }>();
const model = defineModel<PackSettings>({ required: true });

const set = (change: Partial<PackSettings>) => (model.value = { ...model.value, ...change });
const typed = (event: Event) => (event.target as HTMLInputElement).valueAsNumber;
/** An empty field is NaN, which an input cannot take. */
const shownNumber = (n: number) => (Number.isNaN(n) ? "" : n);

const levels = [
  { value: "1", label: "1 Schnellste" },
  { value: "3", label: "3 Schnell" },
  { value: "5", label: "5 Normal" },
  { value: "7", label: "7 Maximum" },
  { value: "9", label: "9 Ultra" },
];
const dictionaries = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 1536, 2048, 3072, 3840].map((mb) => ({
  value: String(mb),
  label: mb >= 1024 && mb % 1024 === 0 ? `${mb / 1024} GB` : `${mb} MB`,
}));

// Memory counts in 1024s, as 7-Zip does.
const decimal = new Intl.NumberFormat("de-DE", { maximumFractionDigits: 1 });
const memoryText = (mb: number) => (mb >= 1024 ? `${decimal.format(mb / 1024)} GB` : `${decimal.format(mb)} MB`);

/** In MB, by the same formula as the server. */
const needed = computed(() => {
  const blocks = Math.max(1, Math.floor(model.value.threads / 2));
  return 300 + blocks * (blocks === 1 ? 10.5 : 18) * model.value.dictionaryMb;
});
const tooMuch = computed(() => props.memory !== null && needed.value * 1024 ** 2 > props.memory);
const problem = computed(() => packProblem(model.value));
</script>

<template>
  <section class="block" aria-labelledby="rules-packing">
    <h2 id="rules-packing">7z packen</h2>
    <div class="card">
      <div class="setting">
        <label for="pack-level">Stärke</label>
        <div>
          <SelectBox
            id="pack-level"
            :model-value="String(model.level)"
            :options="levels"
            @update:model-value="set({ level: Number($event) as PackSettings['level'] })"
          />
        </div>
      </div>
      <div class="setting">
        <span>Verfahren</span>
        <div><span class="fixed">LZMA2</span></div>
      </div>
      <div class="setting">
        <label for="pack-dictionary">Wörterbuch</label>
        <div>
          <SelectBox
            id="pack-dictionary"
            :model-value="String(model.dictionaryMb)"
            :options="dictionaries"
            @update:model-value="set({ dictionaryMb: Number($event) })"
          />
        </div>
      </div>
      <div class="setting">
        <label for="pack-word">Wortgröße</label>
        <div>
          <input id="pack-word" type="number" min="5" max="273" :value="shownNumber(model.wordSize)" @input.stop="set({ wordSize: typed($event) })" />
        </div>
      </div>
      <div class="setting">
        <span id="solid-label">Solide Blöcke</span>
        <div>
          <div class="actions choice" role="group" aria-labelledby="solid-label">
            <button
              v-for="on in [true, false]"
              :key="String(on)"
              type="button"
              class="quiet"
              :aria-pressed="model.solid === on"
              @click="set({ solid: on })"
            >
              {{ on ? "Ja" : "Nein" }}
            </button>
          </div>
        </div>
      </div>
      <div class="setting">
        <label for="pack-threads">Threads</label>
        <div>
          <input id="pack-threads" type="number" min="1" max="64" :value="shownNumber(model.threads)" @input.stop="set({ threads: typed($event) })" />
        </div>
      </div>
      <div class="setting">
        <span>Arbeitsspeicher</span>
        <div>
          <StatusNote v-if="problem" kind="problem">{{ problem }}</StatusNote>
          <template v-else>
            <StatusNote v-if="tooMuch" kind="problem">
              Packen braucht rund {{ memoryText(needed) }} Arbeitsspeicher, dein Server darf {{ memoryText(memory! / 1024 ** 2) }}
              nutzen.
            </StatusNote>
            <p v-else>
              Packen braucht rund {{ memoryText(needed) }} Arbeitsspeicher<template v-if="memory !== null">, dein Server darf
              {{ memoryText(memory / 1024 ** 2) }} nutzen</template>.
            </p>
          </template>
          <p>Jeder PC braucht zum Entpacken bis zu {{ memoryText(model.dictionaryMb) }}.</p>
          <small>7-Zip verkleinert das Wörterbuch auf die Größe des Inhalts, kleine Updates brauchen also weniger.</small>
        </div>
      </div>
    </div>
  </section>
</template>
