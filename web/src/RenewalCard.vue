<script setup lang="ts">
import { computed, onMounted } from "vue";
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
      <p v-if="status.state === 'off'">Diese Fassung ist selbst gebaut und aktualisiert sich nicht selbst.</p>
      <p v-else-if="status.state === 'unknown'">Ob es eine neue Version gibt, ist noch nicht bekannt.</p>
      <p v-else-if="status.state === 'current'">Der Client ist aktuell.</p>
      <p v-else-if="status.state === 'loading'" role="status">Eine neue Version wird geladen …</p>
      <p v-else-if="status.state === 'ready'" role="status">
        {{ next }} ist bereit. Sie wird eingespielt, sobald du Archieve schließt.
      </p>
      <p v-else class="problem" role="status">{{ status.problem }}</p>
    </template>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
    <button v-if="status?.state === 'ready' || status?.state === 'failed'" :disabled="busy" @click="restart">
      Jetzt neu starten
    </button>
  </section>
</template>
