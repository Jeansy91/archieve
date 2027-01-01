<script setup lang="ts">
import { computed } from "vue";
import GamePicture from "./GamePicture.vue";
import MediaIcon from "./MediaIcon.vue";
import { previewAddress, type ExtraFile, type GamePage } from "./lib/api";
import { formatTime, type Album } from "./lib/extras";
import { currentTrack, play, player, toggle } from "./lib/player";

const props = defineProps<{ game: GamePage; album: Album }>();
const emit = defineEmits<{ download: [ExtraFile]; downloadAll: [] }>();

const cover = computed(() => (props.album.cover ? previewAddress(props.game.id, props.album.cover) : props.game.cover));
const current = computed(() => currentTrack.value?.file.path);
const isCurrent = computed(() => props.album.tracks.some((t) => t.file.path === current.value));
const isPlaying = computed(() => isCurrent.value && player.playing);

function start(index: number) {
  if (props.album.tracks[index]!.file.path === current.value) return toggle();
  play({ gameId: props.game.id, album: props.album.title, cover: cover.value, tracks: props.album.tracks }, index);
}

const facts = computed(() => {
  const { artist, tracks, seconds } = props.album;
  const minutes = Math.round(seconds / 60);
  return [
    artist,
    tracks.length === 1 ? "1 Titel" : `${tracks.length} Titel`,
    seconds && (minutes < 60 ? `${Math.max(1, minutes)} Min.` : `${Math.floor(minutes / 60)} Std. ${minutes % 60} Min.`),
  ]
    .filter(Boolean)
    .join(", ");
});
</script>

<template>
  <article class="album">
    <header>
      <div class="cover">
        <img v-if="cover" :src="cover" alt="" />
        <GamePicture v-else :game="game" />
      </div>
      <div>
        <h3>{{ album.title }}</h3>
        <p>{{ facts }}</p>
        <div class="actions">
          <button @click="isCurrent ? toggle() : start(0)">
            <MediaIcon :name="isPlaying ? 'pause' : 'play'" />{{ isPlaying ? "Pause" : "Abspielen" }}
          </button>
          <button class="quiet" @click="emit('downloadAll')"><MediaIcon name="download" />Album herunterladen</button>
        </div>
      </div>
    </header>
    <ol>
      <li v-for="(track, index) in album.tracks" :key="track.file.path" :class="{ current: track.file.path === current }">
        <button
          class="track"
          :aria-label="`${track.title} ${track.file.path === current && player.playing ? 'anhalten' : 'abspielen'}`"
          :aria-current="track.file.path === current || undefined"
          @click="start(index)"
        >
          <span class="number">
            <MediaIcon :name="track.file.path === current && player.playing ? 'pause' : 'play'" />
            <span>{{ index + 1 }}</span>
          </span>
          <span class="title">
            <strong>{{ track.title }}</strong>
            <small v-if="track.artist">{{ track.artist }}</small>
          </span>
          <small v-if="track.seconds">{{ formatTime(track.seconds) }}</small>
        </button>
        <button class="icon" :aria-label="`${track.title} herunterladen`" title="Herunterladen" @click="emit('download', track.file)">
          <MediaIcon name="download" />
        </button>
      </li>
    </ol>
  </article>
</template>
