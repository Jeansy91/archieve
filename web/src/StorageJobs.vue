<script setup lang="ts">
import { computed, nextTick, reactive, useTemplateRef } from "vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api, type StorageJob, type StorageReport } from "./lib/api";
import { activityOf, isActive } from "./lib/convert";
import { formatSize } from "./lib/games";

const props = defineProps<{
  jobs: StorageJob[];
  /** Sends a request and shows the report it answers with. */
  update: (request: () => Promise<StorageReport>) => Promise<void>;
}>();
/** The section is gone together with what had the focus. */
const emit = defineEmits<{ emptied: [] }>();

const limit = 5;
const opened = reactive({ waiting: false, finished: false });

// Failed ones first, so that folding never hides them, then the newest.
const finished = computed(() =>
  props.jobs
    .filter((j) => !isActive(j))
    .reverse()
    .sort((a, b) => Number(b.state === "failed") - Number(a.state === "failed")),
);
const lists = computed(() => {
  const running = props.jobs.filter((j) => j.state === "running");
  const waiting = props.jobs.filter((j) => j.state === "waiting");
  return [
    { key: "running" as const, label: "Läuft", all: running, shown: running },
    { key: "waiting" as const, label: "Wartet", all: waiting, shown: opened.waiting ? waiting : waiting.slice(0, limit) },
    { key: "finished" as const, label: "Erledigt", all: finished.value, shown: opened.finished ? finished.value : finished.value.slice(0, limit) },
  ].filter((l) => l.all.length);
});

const percent = (job: StorageJob) => (job.progress === null ? undefined : Math.floor(job.progress * 100));

function stateText(job: StorageJob) {
  if (job.state === "done") {
    return job.newSize === null ? "Fertig" : `Fertig: ${formatSize(job.size)} → ${formatSize(job.newSize)}`;
  }
  if (job.state === "failed") return "Nicht geklappt";
  if (job.state === "cancelled") return "Abgebrochen";
  const at = percent(job);
  return at === undefined || job.step === "downloads" ? activityOf(job) : `${activityOf(job)}, ${at} %`;
}

const { busy, error, run } = useAction();
const heading = useTemplateRef("heading");

async function act(request: () => Promise<StorageReport>) {
  if (busy.value) return;
  await run(() => props.update(request));
  await nextTick();
  if (document.activeElement && document.activeElement !== document.body) return;
  if (heading.value) heading.value.focus();
  else emit("emptied");
}

async function showAll(key: "waiting" | "finished") {
  opened[key] = true;
  await nextTick();
  // The button is gone: on to what it has opened.
  document.getElementById(`jobs-${key}`)?.focus();
}
</script>

<template>
  <section class="block storage-jobs" aria-labelledby="storage-jobs">
    <div class="bulk">
      <div class="head"><h2 id="storage-jobs" ref="heading" tabindex="-1">Aufträge</h2></div>
      <button v-if="finished.length" type="button" class="quiet" :aria-disabled="busy" @click="act(api.clearStorageJobs)">
        Erledigte ausblenden
      </button>
    </div>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <template v-for="list in lists" :key="list.key">
      <ul :id="`jobs-${list.key}`" class="jobs" :aria-label="list.label" tabindex="-1">
        <li v-for="job in list.shown" :key="job.id" class="job">
          <div class="name">
            <strong>{{ job.title }}</strong>
            <small>{{ job.current }} → {{ job.target }}</small>
            <small :class="{ ok: job.state === 'done' }">{{ stateText(job) }}</small>
          </div>
          <div v-if="isActive(job)" class="actions">
            <button
              type="button"
              class="quiet"
              :aria-label="`Abbrechen: ${job.title}, ${job.current}`"
              :aria-disabled="busy"
              @click="act(() => api.cancelStorageJob(job.id))"
            >
              Abbrechen
            </button>
          </div>
          <div
            v-if="job.state === 'running' && job.step !== 'downloads'"
            class="done"
            role="progressbar"
            :aria-label="`Fortschritt: ${job.title}`"
            aria-valuemin="0"
            aria-valuemax="100"
            :aria-valuenow="percent(job)"
          >
            <div :style="{ width: `${percent(job) ?? 0}%` }" />
          </div>
          <!-- No alert: old failures must not interrupt whoever opens the page. -->
          <StatusNote v-if="job.state === 'failed' && job.message" kind="error" role="group">{{ job.message }}</StatusNote>
        </li>
      </ul>
      <div v-if="list.all.length > list.shown.length && list.key !== 'running'" class="actions">
        <button type="button" class="quiet" @click="showAll(list.key)">
          Alle {{ list.all.length }} {{ list.key === "waiting" ? "wartenden" : "erledigten" }} anzeigen
        </button>
      </div>
    </template>
  </section>
</template>
