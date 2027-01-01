<script setup lang="ts">
import { computed, nextTick, useTemplateRef } from "vue";
import InstallRow from "../InstallRow.vue";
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
    <p v-if="remote.error" class="error" role="alert">{{ remote.error }}</p>
    <p v-else-if="!remote.loaded" role="status">Wird geladen …</p>
    <template v-else>
      <section v-for="section in sections" :key="section.title">
        <h2 v-if="section.title">{{ section.title }}</h2>
        <ul class="jobs">
          <InstallRow v-for="install in section.installs" :key="install.id" :install="install" :changed="changed" />
        </ul>
      </section>
      <p v-if="!sections.length">
        Hier ist noch nichts. Öffne ein Spiel in der <RouterLink to="/">Bibliothek</RouterLink> und wähle, auf welchem PC es installiert werden soll.
      </p>
    </template>
    <p><RouterLink to="/pcs">Meine PCs</RouterLink></p>
  </main>
</template>
