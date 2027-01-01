<script setup lang="ts">
import type { System } from "./lib/api";

defineProps<{ system: System }>();
</script>

<script lang="ts">
export const systemNames = { windows: "Windows", linux: "Linux", mac: "Mac" };
</script>

<template>
  <svg class="system" viewBox="0 0 24 24" role="img" :aria-label="systemNames[system]">
    <title>{{ systemNames[system] }}</title>
    <path v-if="system === 'windows'" d="M3 5.5 21 3v18L3 18.5zM11 4.4v15.2M3 12h18" />
    <template v-else-if="system === 'linux'">
      <path d="M8.3 6.3C8.3 3.8 9.8 2.3 12 2.3s3.7 1.5 3.7 4c0 2.9.5 4 1.9 6 1 1.5 1.6 2.7 1.6 4.2M4.8 16.5c0-1.5.6-2.7 1.6-4.2 1.4-2 1.9-3.1 1.9-6" />
      <path d="M5.6 15.3 9.4 19c.9 1-.1 2.7-1.5 2.5L3.6 20.700c-1-.2-1.200-1.100-.7-1.900zM18.400 15.300 14.600 19c-.9 1 .1 2.700 1.500 2.500l4.300-.8c1-.2 1.200-1.100.7-1.900zM9.700 20.300h4.600" />
      <path d="M10.200 8.200 12 7.300l1.800.9L12 9.600zM10.500 5.300v.5M13.500 5.300v.5" />
    </template>
    <path
      v-else
      d="M12 7.500c-1.200 0-2.100-.9-3.800-.9C5.500 6.600 3.800 9 3.800 12.200c0 4.300 2.800 8.800 5.200 8.800 1.200 0 1.800-.7 3.100-.7s1.800.7 3 .7c1.900 0 3.900-2.900 4.700-5.500-1.900-.8-2.900-2.200-2.900-4 0-1.600.8-2.800 2.200-3.600-.9-1-2.100-1.300-3.300-1.300-1.700 0-2.600.9-3.800.9zM12 5.200c0-2 1.400-3.500 3.200-3.700.1 2-1.300 3.700-3.200 3.700z"
    />
  </svg>
</template>
