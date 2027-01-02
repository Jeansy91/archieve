<script setup lang="ts">
import { nextTick, ref, useTemplateRef } from "vue";
import { useRouter } from "vue-router";
import MediaIcon from "../MediaIcon.vue";
import StatusNote from "../StatusNote.vue";
import { formatDate, useAction } from "../lib/action";
import { api, type Device, type System } from "../lib/api";
import { changeInstalls, remote, watchInstalls } from "../lib/installs";

watchInstalls();

// The router keeps the previous address in the history state, also over a reload.
const router = useRouter();
const previous: unknown = window.history.state?.back;
const from = typeof previous === "string" ? router.resolve(previous) : null;
const way =
  from?.name === "installs"
    ? { to: "/installationen", label: "Installationen" }
    : from?.name === "game"
      ? { to: from.fullPath, label: "Zum Spiel" }
      : { to: "/konto", label: "Zum Konto" };

const systems: Record<System, string> = { windows: "Windows", linux: "Linux", mac: "Mac" };
const timeFormat = new Intl.DateTimeFormat("de-DE", { timeStyle: "short" });
const dayFormat = new Intl.RelativeTimeFormat("de-DE", { numeric: "auto" });

function seen({ isOnline, lastSeenAt }: Device) {
  if (isOnline) return "eingeschaltet";
  const then = new Date(lastSeenAt);
  // Whole calendar days, also over a change of the clocks.
  const days = Math.round((new Date(then).setHours(0, 0, 0, 0) - new Date().setHours(0, 0, 0, 0)) / 86_400_000);
  const day = days >= -2 ? dayFormat.format(Math.min(days, 0), "day") : `am ${formatDate(lastSeenAt)}`;
  return `zuletzt gesehen ${day} um ${timeFormat.format(then)}`;
}

const { busy, error, run } = useAction();
/** Id of the PC that waits for the confirmation to be removed. */
const pending = ref("");
const heading = useTemplateRef("heading");
const list = useTemplateRef("list");

const focus = async (id: string, selector: string) => {
  await nextTick();
  list.value?.querySelector<HTMLElement>(`[data-device="${id}"] ${selector}`)?.focus();
};

function ask(id: string) {
  pending.value = id;
  error.value = "";
  void focus(id, "[data-back]");
}

function keep(id: string) {
  pending.value = "";
  void focus(id, "[data-remove]");
}

async function remove(id: string) {
  await run(() => changeInstalls(() => api.removeDevice(id)));
  await nextTick();
  if (error.value) return focus(id, "[data-back]");
  pending.value = "";
  heading.value?.focus();
}
</script>

<template>
  <main class="page remote-page">
    <header class="page-head">
      <RouterLink class="way-back" :to="way.to"><MediaIcon name="back" />{{ way.label }}</RouterLink>
      <h1 ref="heading" tabindex="-1">Meine PCs</h1>
    </header>
    <StatusNote v-if="remote.error" kind="error" large>{{ remote.error }}</StatusNote>
    <StatusNote v-else-if="!remote.loaded" kind="loading" large>Wird geladen …</StatusNote>
    <template v-else>
      <ul v-if="remote.devices.length" ref="list" class="rows devices">
        <li v-for="device in remote.devices" :key="device.id" :data-device="device.id">
          <div>
            <strong>{{ device.name }}</strong>
            <small>{{ systems[device.system] }}, {{ seen(device) }}</small>
          </div>
          <div v-if="pending === device.id" class="confirm">
            <p>Der PC wird abgemeldet. Installierte Spiele bleiben dort.</p>
            <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
            <div class="actions">
              <button class="danger" :disabled="busy" @click="remove(device.id)">PC entfernen</button>
              <button class="quiet" data-back :disabled="busy" @click="keep(device.id)">Abbrechen</button>
            </div>
          </div>
          <button v-else class="quiet" data-remove :aria-label="`Entfernen: ${device.name}`" :disabled="busy" @click="ask(device.id)">
            Entfernen
          </button>
        </li>
      </ul>
      <StatusNote v-else kind="empty" icon="pc" title="Noch kein PC verbunden">Wie das geht, steht gleich hier drunter.</StatusNote>
    </template>

    <section class="card">
      <h2>So verbindest du einen PC</h2>
      <ol class="steps">
        <li>Hol dir den <RouterLink to="/windows-client">Client</RouterLink> und installiere ihn auf dem PC.</li>
        <li>Melde dich dort an.</li>
        <li>Schalte in seinen Einstellungen „Installationen aus dem Web erlauben“ ein.</li>
      </ol>
    </section>
  </main>
</template>
