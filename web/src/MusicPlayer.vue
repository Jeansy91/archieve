<script setup lang="ts">
import MediaIcon from "./MediaIcon.vue";
import { formatTime } from "./lib/extras";
import { currentTrack, player, seek, setVolume, step, stop, toggle } from "./lib/player";

const valueOf = (event: Event) => Number((event.target as HTMLInputElement).value);
const filled = (part: number) => ({ "--filled": `${Math.min(100, part * 100)}%` });
</script>

<template>
  <section v-if="player.list && currentTrack" class="player" aria-label="Musik">
    <RouterLink :to="{ name: 'extras', params: { id: player.list.gameId } }" class="playing">
      <span class="cover"><img v-if="player.list.cover" :src="player.list.cover" alt="" /></span>
      <span>
        <strong>{{ currentTrack.title }}</strong>
        <small v-if="player.error" class="error" role="alert">{{ player.error }}</small>
        <small v-else>{{ currentTrack.artist ?? player.list.album }}</small>
      </span>
    </RouterLink>
    <div class="controls">
      <button class="icon" aria-label="Vorheriger Titel" @click="step(-1)"><MediaIcon name="previous" /></button>
      <button class="icon main" :aria-label="player.playing ? 'Pause' : 'Abspielen'" @click="toggle">
        <MediaIcon :name="player.playing ? 'pause' : 'play'" />
      </button>
      <button class="icon" aria-label="Nächster Titel" :disabled="player.index === player.list.tracks.length - 1" @click="step(1)">
        <MediaIcon name="next" />
      </button>
    </div>
    <div class="progress">
      <small>{{ formatTime(player.time) }}</small>
      <input
        type="range"
        min="0"
        step="any"
        :max="player.duration || 1"
        :value="player.time"
        :style="filled(player.time / (player.duration || 1))"
        :aria-valuetext="`${formatTime(player.time)} von ${formatTime(player.duration)}`"
        aria-label="Stelle im Titel"
        @input="seek(valueOf($event))"
      />
      <small>{{ formatTime(player.duration) }}</small>
    </div>
    <label class="volume">
      <MediaIcon name="volume" />
      <input
        type="range"
        min="0"
        max="1"
        step="0.01"
        :value="player.volume"
        :style="filled(player.volume)"
        aria-label="Lautstärke"
        @input="setVolume(valueOf($event))"
      />
    </label>
    <button class="icon" aria-label="Player schließen" @click="stop"><MediaIcon name="close" /></button>
  </section>
</template>
