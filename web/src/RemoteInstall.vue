<script setup lang="ts">
import { computed, nextTick, ref, useTemplateRef, watch } from "vue";
import InstallRow from "./InstallRow.vue";
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api, type Device, type DeviceFolder, type GameVersions, type System } from "./lib/api";
import { formatSize } from "./lib/games";
import { changeInstalls, isActive, remote, watchInstalls } from "./lib/installs";

const props = defineProps<{
  id: string;
  /** Of the game, in bytes. */
  size: number;
  /** Null as long as they are not loaded. */
  versions: GameVersions | null;
  /** In the library. A game that is not cannot be ordered, but what was ordered stays. */
  isReady: boolean;
}>();

watchInstalls();

const systems: Record<System, string> = { windows: "Windows", linux: "Linux", mac: "Mac" };
const jobs = computed(() => remote.installs.filter((i) => i.game.id === props.id));

/** Why a PC cannot be chosen, or "". */
function refusal({ id, system, games, folders }: Device) {
  if (games.includes(props.id)) return "Schon installiert";
  if (jobs.value.some((i) => i.device.id === id && isActive(i))) return "Ist schon unterwegs";
  if (!props.versions?.versions.some((v) => v.system === system)) return `Keine Version für ${systems[system]} vorhanden`;
  return folders.length ? "" : "Dort ist noch kein Installationspfad gewählt";
}
const about = (device: Device) =>
  refusal(device) || (device.isOnline ? "Eingeschaltet" : "Ausgeschaltet, startet beim nächsten Einschalten");

const usable = computed(() => remote.devices.filter((d) => !refusal(d)));

// Storage may be blocked. Then nothing is remembered.
const lastKey = "archieve-last-pc";
function lastUsed() {
  try {
    return localStorage.getItem(lastKey);
  } catch {
    return null;
  }
}
function remember(id: string) {
  try {
    localStorage.setItem(lastKey, id);
  } catch {
    // Only a comfort.
  }
}

/** The PC used last, else one that is on, else the first. */
function preferred() {
  const last = lastUsed();
  return (usable.value.find((d) => d.id === last) ?? usable.value.find((d) => d.isOnline) ?? usable.value[0])?.id ?? "";
}

const pickedPc = ref("");
const pc = computed(() => usable.value.find((d) => d.id === pickedPc.value));
// The choice stays while other PCs come and go.
watch(
  () => usable.value.map((d) => d.id).join(),
  () => pc.value || (pickedPc.value = preferred()),
);

const hasRoom = ({ free }: DeviceFolder) => free === null || free >= props.size;
const pickedFolder = ref("");
const folder = computed(() => {
  const roomy = pc.value?.folders.filter(hasRoom) ?? [];
  return roomy.find((f) => f.path === pickedFolder.value) ?? roomy.find((f) => f.isDefault) ?? roomy[0];
});

const freeText = (free: number | null) => (free === null ? "" : `${pc.value!.isOnline ? "" : "zuletzt "}${formatSize(free)} frei`);
const folderText = (f: DeviceFolder) =>
  [freeText(f.free), f.isDefault && "Standard", !hasRoom(f) && "zu wenig Platz"].filter(Boolean).join(", ");

const title = computed(() => {
  const states = jobs.value.map((i) => i.state);
  if (states.includes("loading") || states.includes("unpacking")) return "Wird installiert";
  if (states.includes("waiting")) return "Ist vorgemerkt";
  return states.includes("done") ? "Installiert" : "Nicht geklappt";
});

const section = useTemplateRef("section");
const { busy, error, run } = useAction();
const choosing = ref(false);

/** The dialog focuses the first PC, which may not be the chosen one. */
async function open() {
  pickedPc.value = preferred();
  pickedFolder.value = "";
  error.value = "";
  choosing.value = true;
  await nextTick();
  section.value?.querySelector<HTMLElement>("input:checked")?.focus();
}

/** The focused element may be gone. Then the focus goes to what there is to tell. */
async function keepFocus() {
  await nextTick();
  if (document.activeElement && document.activeElement !== document.body) return;
  section.value?.querySelector<HTMLElement>("[data-jobs], [data-open]")?.focus();
}

async function install() {
  const device = pc.value!.id;
  const path = folder.value!.path;
  await run(async () => {
    await changeInstalls(() => api.addInstall(props.id, device, path));
    remember(device);
    choosing.value = false;
  });
  if (!choosing.value) await keepFocus();
}
</script>

<template>
  <section v-if="versions && (isReady ? versions.versions.length : jobs.length) && (remote.loaded || remote.error)" ref="section" class="remote" aria-label="Installation">
    <StatusNote v-if="remote.error" kind="error">{{ remote.error }}</StatusNote>
    <template v-else>
      <template v-if="jobs.length">
        <h2 data-jobs tabindex="-1">{{ title }}</h2>
        <ul class="jobs">
          <InstallRow v-for="job in jobs" :key="job.id" :install="job" :changed="keepFocus" />
        </ul>
      </template>
      <div class="actions">
        <button v-if="isReady && (!jobs.length || usable.length)" data-open :class="{ quiet: jobs.length }" @click="open">
          {{ jobs.length ? "Auf weiterem PC installieren" : "Installieren" }}
        </button>
        <RouterLink v-if="jobs.length" to="/installationen">Alle Installationen</RouterLink>
      </div>
    </template>

    <ModalDialog v-if="choosing" title="Auf welchem PC installieren?" :busy="busy" @close="choosing = false">
      <StatusNote v-if="!remote.devices.length" kind="empty" icon="pc">
        Du hast noch keinen PC verbunden. <RouterLink to="/pcs">So verbindest du einen PC</RouterLink>
      </StatusNote>
      <template v-else>
        <div class="picks" role="radiogroup" aria-label="PC">
          <label v-for="device in remote.devices" :key="device.id" class="pick">
            <input
              type="radio"
              name="remote-pc"
              :value="device.id"
              :checked="pc?.id === device.id"
              :disabled="busy || !!refusal(device)"
              @change="pickedPc = device.id"
            />
            <span>
              <strong>{{ device.name }}</strong>
              <small>{{ about(device) }}</small>
            </span>
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m12 2 3 7 7.5.6-5.7 4.9 1.8 7.5L12 18l-6.6 4 1.8-7.5L1.5 9.6 9 9z" /></svg>
          </label>
        </div>

        <template v-if="pc && pc.folders.length > 1">
          <h3 id="remote-folder">Wohin?</h3>
          <div class="picks" role="radiogroup" aria-labelledby="remote-folder">
            <label v-for="f in pc.folders" :key="f.path" class="pick">
              <input
                type="radio"
                name="remote-folder"
                :value="f.path"
                :checked="folder?.path === f.path"
                :disabled="busy || !hasRoom(f)"
                @change="pickedFolder = f.path"
              />
              <span>
                <strong>{{ f.path }}</strong>
                <small v-if="folderText(f)">{{ folderText(f) }}</small>
              </span>
              <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m12 2 3 7 7.5.6-5.7 4.9 1.8 7.5L12 18l-6.6 4 1.8-7.5L1.5 9.6 9 9z" /></svg>
            </label>
          </div>
          <StatusNote v-if="!folder" kind="problem">Auf diesem PC ist in keinem Ordner genug Platz.</StatusNote>
        </template>
        <small v-else-if="pc && folder">
          Installiert wird in {{ folder.path }}{{ folder.free === null ? "" : `, ${freeText(folder.free)}` }}.
        </small>
        <StatusNote v-else-if="pc" kind="problem">
          In {{ pc.folders[0]!.path }} ist zu wenig Platz, {{ freeText(pc.folders[0]!.free) }}.
        </StatusNote>
      </template>
      <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>

      <template #actions>
        <button v-if="remote.devices.length" :disabled="busy || !folder" @click="install">Installieren</button>
        <button class="quiet" :disabled="busy" @click="choosing = false">Abbrechen</button>
      </template>
    </ModalDialog>
  </section>
</template>
