<script setup lang="ts">
import DownloadCard from "../DownloadCard.vue";
import RemoteAccess from "../RemoteAccess.vue";
import RenewalCard from "../RenewalCard.vue";
import StartupCard from "../StartupCard.vue";
import StorageCard from "../StorageCard.vue";
</script>

<template>
  <main class="page">
    <h1>Einstellungen</h1>

    <StorageCard />

    <DownloadCard />

    <StartupCard />

    <RemoteAccess />

    <RenewalCard />
  </main>
</template>
