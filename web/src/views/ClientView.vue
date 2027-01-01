<script setup lang="ts">
import { onMounted, ref } from "vue";
import { api, type ClientInstaller } from "../lib/api";
import { formatSize } from "../lib/games";

const releases = "https://github.com/Jeansy91/archieve/releases/latest";

/** Undefined until the server has answered. Null: it has no installer to offer. */
const installer = ref<ClientInstaller | null>();
onMounted(async () => {
  installer.value = await api.clientInstaller().then(
    (found) => found.installer,
    () => null,
  );
});

const address = location.origin;
const field = ref<HTMLInputElement>();
const copied = ref(false);

async function copy() {
  try {
    await navigator.clipboard.writeText(address);
    copied.value = true;
  } catch {
    // Browsers only offer the clipboard over HTTPS.
    field.value!.select();
    copied.value = document.execCommand("copy");
  }
}
</script>

<template>
  <main class="page">
    <h1>Windows-Client</h1>

    <section class="card">
      <p>Er zeigt dieselbe Bibliothek wie diese Seite und installiert, aktualisiert und startet deine Spiele.</p>
      <template v-if="installer !== undefined">
        <a
          class="button"
          :href="installer ? '/api/client/installer' : releases"
          :download="installer?.name"
          :target="installer ? undefined : '_blank'"
          :rel="installer ? undefined : 'noopener noreferrer'"
        >
          Client für Windows herunterladen
        </a>
        <small v-if="installer">{{ formatSize(installer.size) }}</small>
        <small v-else>Der Link führt zu GitHub. Der Installer ist die Datei, die auf „-setup.exe“ endet.</small>
      </template>
    </section>

    <section class="card">
      <h2>Installieren und anmelden</h2>
      <ol class="steps">
        <li>Der Installer ist nicht signiert. Fragt dein Browser nach, wähle „Behalten“.</li>
        <li>Öffne die Datei. Warnt Windows, klicke auf „Weitere Informationen“ und dann auf „Trotzdem ausführen“.</li>
        <li>Gib im Client die Adresse des Servers ein und melde dich an.</li>
      </ol>
      <div class="link">
        <label>
          Adresse des Servers
          <input ref="field" :value="address" readonly @focus="($event.target as HTMLInputElement).select()" />
        </label>
        <button class="quiet" @click="copy">{{ copied ? "Kopiert" : "Kopieren" }}</button>
      </div>
    </section>
  </main>
</template>
