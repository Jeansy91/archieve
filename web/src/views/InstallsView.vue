<script setup lang="ts">
import { computed, nextTick, useTemplateRef } from "vue";
import InstallRow from "../InstallRow.vue";
import StatusNote from "../StatusNote.vue";
import { isActive, remote, watchInstalls } from "../lib/installs";

watchInstalls();

const sections = computed(() =>
  [
    { title: "", installs: remote.installs.filter(isActive) },
    { title: "Nicht geklappt", installs: remote.installs.filter((i) => i.state === "failed") },
    { title: "Fertig", installs: remote.installs.filter((i) => i.state === "done") },
  ].filter((s) => s.installs.length),
);

const heading = useTemplateRef("heading");

/** The focus stays with the row, or goes to the first one left. */
async function changed(id: string) {
  await nextTick();
  if (document.activeElement && document.activeElement !== document.body) return;
  const button = document.querySelector<HTMLElement>(`[data-install="${id}"] button`) ?? document.querySelector<HTMLElement>(".job button");
  (button ?? heading.value)?.focus();
}
</script>

<template>
  <main class="page remote-page">
    <h1 ref="heading" tabindex="-1">Installationen</h1>
    <StatusNote v-if="remote.error" kind="error" large>{{ remote.error }}</StatusNote>
    <StatusNote v-else-if="!remote.loaded" kind="loading" large>Wird geladen …</StatusNote>
    <template v-else>
      <section v-for="section in sections" :key="section.title">
        <h2 v-if="section.title">{{ section.title }}</h2>
        <ul class="jobs">
          <InstallRow v-for="install in section.installs" :key="install.id" :install="install" :changed="changed" />
        </ul>
      </section>
      <StatusNote v-if="!sections.length" kind="empty" icon="download" title="Noch keine Installationen">
        Öffne ein Spiel in der Bibliothek und wähle, auf welchem PC es installiert werden soll.
        <template #actions><RouterLink class="button" to="/">Zur Bibliothek</RouterLink></template>
      </StatusNote>
    </template>
    <p><RouterLink to="/pcs">Meine PCs</RouterLink></p>
  </main>
</template>
