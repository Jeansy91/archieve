<script setup lang="ts">
import { ref } from "vue";
import { useRouter } from "vue-router";
import FoldArt from "../FoldArt.vue";
import StatusNote from "../StatusNote.vue";
import { client } from "../lib/client";

const router = useRouter();
const address = ref("");
const busy = ref(false);
const error = ref("");

async function connect() {
  busy.value = true;
  error.value = "";
  try {
    await client.connect(address.value);
    await router.push("/");
  } catch (e) {
    error.value = String(e);
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <main class="entry">
    <FoldArt />
    <div class="entry-form">
      <h1>Mit deinem Server verbinden</h1>
      <p>Archieve läuft auf einem Server, zum Beispiel auf deinem NAS. Die Adresse ist dieselbe wie im Browser.</p>
      <form @submit.prevent="connect">
        <label>
          Adresse
          <input v-model="address" required autofocus spellcheck="false" autocapitalize="off" placeholder="nas:8080" />
        </label>
        <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
        <button :disabled="busy">{{ busy ? "Verbinde …" : "Verbinden" }}</button>
      </form>
    </div>
  </main>
</template>
