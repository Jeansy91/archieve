<script setup lang="ts">
import { computed, ref, watch } from "vue";
import type { Game } from "./lib/api";

const props = defineProps<{
  game: Pick<Game, "title" | "cover">;
  /** A wide drawing for the top of the game's page, even if there is a cover. */
  wide?: boolean;
}>();

const broken = ref(false);
watch(
  () => props.game.cover,
  () => (broken.value = false),
);

/** Always the same number for the same title, so a game keeps its drawing. */
const seed = computed(() => [...props.game.title].reduce((sum, c) => (sum * 31 + c.codePointAt(0)!) >>> 0, 7));
const palette = computed(() => `art-${seed.value % 6}`);
const scene = computed(() => Math.floor(seed.value / 6) % 4);
const shift = computed(() => (Math.floor(seed.value / 24) % 5) * 9 - 18);
</script>

<template>
  <img v-if="game.cover && !wide && !broken" :src="game.cover" alt="" loading="lazy" decoding="async" @error="broken = true" />
  <svg v-else-if="wide" :class="palette" viewBox="0 0 320 120" preserveAspectRatio="xMidYMid slice" aria-hidden="true">
    <path d="M0 0H320V120H0Z" fill="var(--sky)" />
    <circle :cx="190 + shift * 3" cy="50" r="27" fill="var(--sun)" />
    <path d="M-10 92 46 40 84 78 128 50 176 88 226 44 268 76 296 54 330 82V120H-10Z" fill="var(--far)" />
    <path d="M-10 104 90 76 190 102 276 78 330 96V120H-10Z" fill="var(--near)" />
  </svg>
  <!-- No cover found: a small landscape of flat planes. -->
  <svg v-else :class="palette" viewBox="0 0 120 160" preserveAspectRatio="xMidYMid slice" aria-hidden="true">
    <path d="M0 0H120V160H0Z" fill="var(--sky)" />
    <template v-if="scene === 0">
      <circle :cx="60 + shift" cy="62" r="27" fill="var(--sun)" />
      <path d="M-10 118 32 66 62 104 88 78 130 124V160H-10Z" fill="var(--far)" />
      <path d="M-10 142 40 112 130 146V160H-10Z" fill="var(--near)" />
    </template>
    <template v-else-if="scene === 1">
      <path :d="`M${70 + shift} -5H${104 + shift}L${80 + shift} 165H${46 + shift}Z`" fill="var(--far)" />
      <path :d="`M${36 + shift} -5H${70 + shift}L${46 + shift} 165H${12 + shift}Z`" fill="var(--sun)" />
      <path d="M-10 128 130 104V160H-10Z" fill="var(--near)" />
    </template>
    <template v-else-if="scene === 2">
      <circle :cx="60 + shift" cy="96" r="36" fill="var(--sun)" />
      <path d="M-10 96H130V160H-10Z" fill="var(--near)" />
      <path :d="`M${34 + shift} 104H${86 + shift}L${80 + shift} 111H${40 + shift}Z`" fill="var(--sun)" />
      <path :d="`M${42 + shift} 118H${78 + shift}L${73 + shift} 124H${47 + shift}Z`" fill="var(--sun)" />
      <path d="M-10 96 18 74 40 96Z" fill="var(--far)" />
    </template>
    <template v-else>
      <circle :cx="86 - shift" cy="36" r="13" fill="var(--sun)" />
      <path d="M14 160V84H38V66H58V98H74V52H96V112H112V160Z" fill="var(--far)" />
      <path d="M-10 132H28V118H52V138H130V160H-10Z" fill="var(--near)" />
    </template>
  </svg>
</template>
