<script setup lang="ts">
import { computed, ref } from "vue";
import DrivePicker from "./DrivePicker.vue";
import ModalDialog from "./ModalDialog.vue";
import SelectBox from "./SelectBox.vue";
import ShortcutPicker from "./ShortcutPicker.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told, type GameVersion } from "./lib/api";
import { client, type Places } from "./lib/client";
import { space, spaceText, watchSpace } from "./lib/folders";
import { installed, refresh, system } from "./lib/installed";

const props = defineProps<{
  title: string;
  /** What can be installed on this computer, newest first. Never empty. */
  versions: GameVersion[];
  busy: boolean;
  error: string;
}>();
const emit = defineEmits<{ close: []; install: [version: string | null, folder: string | null, shortcuts: Places | null] }>();

const lastKey = "archieve-shortcuts";
/** What was chosen the last time, both if that is unknown. */
function lastShortcuts(): Places {
  try {
    const last = JSON.parse(localStorage.getItem(lastKey) ?? "null");
    return { desktop: last?.desktop !== false, menu: last?.menu !== false };
  } catch {
    return { desktop: true, menu: true };
  }
}
const shortcuts = ref(lastShortcuts());
function rememberShortcuts() {
  try {
    localStorage.setItem(lastKey, JSON.stringify(shortcuts.value));
  } catch {
    // Only the next preselection is lost.
  }
}

const picked = ref<string | null>(null);
const version = computed(() => (props.versions.find((v) => v.version === picked.value) ?? props.versions[0]!).version);
// SelectBox takes strings, so no number is "".
const versionText = computed({
  get: () => version.value ?? "",
  set: (value) => (picked.value = value || null),
});
const versionOptions = computed(() =>
  props.versions.map((v) => ({ value: v.version ?? "", label: `${v.version ?? "Ohne Nummer"}${v.isNewest ? " (neueste)" : ""}` })),
);

const pickedFolder = ref<string | null>(null);
/** The default, until the user picks another one that is still there. */
const folder = computed({
  get: () => installed.folders.find((f) => f.path === pickedFolder.value)?.path ?? installed.folder ?? "",
  set: (value) => (pickedFolder.value = value),
});
const folderOptions = computed(() =>
  installed.folders.map(({ path }) => {
    const free = space[path] === null ? "nicht erreichbar" : spaceText(path);
    return { value: path, label: free ? `${path} (${free})` : path };
  }),
);
watchSpace();
const unreachable = computed(() => space[folder.value] === null);
const folderText = computed(() => {
  const free = unreachable.value ? "" : spaceText(folder.value);
  return free ? `${folder.value} (${free})` : folder.value;
});

/** The folder on a drive that is added along with installing, while there is none yet. */
const added = ref("");
const picking = ref(false);
const adding = useAction();
const waiting = computed(() => props.busy || adding.busy.value || picking.value);
const ready = computed(() => (folder.value ? !unreachable.value : !!added.value));

async function install() {
  if (waiting.value || !ready.value) return;
  if (!folder.value) {
    await adding.run(async () => {
      try {
        await told(client.addGamesFolder(added.value));
      } finally {
        await refresh();
      }
    });
    if (adding.error.value) return;
  }
  const wanted = system === "mac" ? null : shortcuts.value;
  if (wanted) rememberShortcuts();
  emit("install", version.value, installed.folders.length > 1 ? folder.value : null, wanted);
}
</script>

<template>
  <ModalDialog class="install-dialog" :title="`${title} installieren`" :busy="waiting" @close="emit('close')">
    <div v-if="versions.length > 1" class="field">
      <label for="install-version">Version</label>
      <SelectBox id="install-version" v-model="versionText" :options="versionOptions" />
    </div>
    <div v-else-if="version" class="field">
      <span>Version</span>
      <p>{{ version }}</p>
    </div>

    <template v-if="folder">
      <div v-if="installed.folders.length > 1" class="field">
        <label for="install-folder">Installieren in</label>
        <SelectBox id="install-folder" v-model="folder" :options="folderOptions" />
      </div>
      <div v-else class="field">
        <span>Installieren in</span>
        <p>{{ folderText }}</p>
      </div>
      <StatusNote v-if="unreachable" role="status" kind="error">Dieser Ordner ist gerade nicht erreichbar. Ist das Laufwerk verbunden?</StatusNote>
      <RouterLink to="/einstellungen">Ordner verwalten</RouterLink>
    </template>
    <div v-else class="field">
      <span>Installieren in</span>
      <DrivePicker v-model="added" v-model:picking="picking" :disabled="waiting" @confirm="install" />
    </div>

    <ShortcutPicker v-if="system !== 'mac'" v-model="shortcuts" :disabled="waiting" />

    <StatusNote v-if="error || adding.error.value" kind="error">{{ error || adding.error.value }}</StatusNote>

    <template #actions>
      <button class="quiet" :disabled="waiting" @click="emit('close')">Abbrechen</button>
      <button :disabled="waiting || !ready" @click="install">Installieren</button>
    </template>
  </ModalDialog>
</template>
