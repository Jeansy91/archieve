<script setup lang="ts">
import { computed, onMounted } from "vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { told } from "./lib/api";
import { client } from "./lib/client";
import { system } from "./lib/installed";
import { loadRenewal, renewal } from "./lib/renewal";

const { busy, error, run } = useAction();
const status = computed(() => renewal.status);
const next = computed(() => `Version ${status.value?.next} (Build ${status.value?.nextBuild})`);

const restart = () => run(() => told(client.renew()));

onMounted(() => run(loadRenewal));
</script>

<template>
  <section class="card">
    <h2>{{ system === "windows" ? "Archieve für Windows" : "Archieve-Client" }}</h2>
    <template v-if="status">
      <p>Version {{ status.version }}<template v-if="status.build">, Build {{ status.build }}</template></p>
      <StatusNote v-if="status.state === 'off'" kind="empty">Diese Fassung ist selbst gebaut und aktualisiert sich nicht selbst.</StatusNote>
      <StatusNote v-else-if="status.state === 'unknown'" kind="empty">Ob es eine neue Version gibt, ist noch nicht bekannt.</StatusNote>
      <StatusNote v-else-if="status.state === 'current'" kind="success" role="none">Der Client ist aktuell.</StatusNote>
      <StatusNote v-else-if="status.state === 'loading'" kind="loading">Eine neue Version wird geladen …</StatusNote>
      <StatusNote v-else-if="status.state === 'ready'" kind="success">
        {{ next }} ist bereit. Sie wird eingespielt, wenn du Archieve beendest oder es ein paar Minuten neben der Uhr gewartet hat.
      </StatusNote>
      <StatusNote v-else role="status" kind="problem">{{ status.problem }}</StatusNote>
    </template>
    <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    <button v-if="status?.state === 'ready' || status?.state === 'failed'" :disabled="busy" @click="restart">
      Jetzt neu starten
    </button>
  </section>
</template>
