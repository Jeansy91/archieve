<script setup lang="ts">
import { ref } from "vue";
import type { Candidate } from "./lib/api";

/** One entry in the list of the match picker. The slot holds what can be done with it. */
defineProps<{ entry: Candidate; current: boolean }>();

const broken = ref(false);
</script>

<template>
  <li>
    <img v-if="entry.picture && !broken" :src="entry.picture" alt="" loading="lazy" @error="broken = true" />
    <svg v-else viewBox="0 0 460 215" aria-hidden="true">
      <circle cx="300" cy="80" r="34" fill="var(--line)" />
      <path d="M60 215 170 95 240 170 300 125 400 215Z" fill="var(--line)" />
    </svg>
    <div>
      <strong>{{ entry.title }}</strong>
      <small>{{ [entry.year, entry.shop].filter(Boolean).join(", ") }}</small>
      <p v-if="current || entry.fits" class="tags">
        <span v-if="current" class="tag">Aktuell</span>
        <span v-if="entry.fits" class="tag">Passt</span>
      </p>
      <slot />
    </div>
  </li>
</template>
