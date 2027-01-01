<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from "vue";
import { useRoute } from "vue-router";
import AppLogo from "./AppLogo.vue";
import MediaIcon from "./MediaIcon.vue";
import { inClient } from "./lib/client";
import { activeCount } from "./lib/installs";
import { manages, session } from "./lib/session";
import { wishNews } from "./lib/wishes";

defineProps<{ /** Signing out is on its way. */ busy: boolean }>();
const emit = defineEmits<{ signOut: [] }>();

const wishCount = computed(() => wishNews.news + (manages.value ? wishNews.waiting : 0));
const wishLabel = computed(() => {
  if (!wishCount.value) return undefined;
  const { news, waiting } = wishNews;
  const parts = ["Wünsche"];
  if (news) parts.push(news === 1 ? "1 Neuigkeit" : `${news} Neuigkeiten`);
  if (manages.value && waiting) parts.push(waiting === 1 ? "1 wartet auf dich" : `${waiting} warten auf dich`);
  return parts.join(", ");
});

const installLabel = computed(() => (activeCount.value ? `Installationen, ${activeCount.value} unterwegs` : undefined));

// Where the page is narrow, the links are in a menu. Elsewhere the button is hidden and `open` changes nothing.
const open = ref(false);
const button = ref<HTMLButtonElement | null>(null);
const menu = ref<HTMLElement | null>(null);
const inside = (node: EventTarget | null) =>
  node instanceof Node && !!(button.value?.contains(node) || menu.value?.contains(node));

// The bar stays at the top. What sticks or scrolls below it needs its height, which is measured
// because the links can wrap and the text size varies.
const box = ref<HTMLElement | null>(null);
const root = document.documentElement;
const sizes = new ResizeObserver(() =>
  root.style.setProperty("--topbar", `${Math.floor(box.value!.getBoundingClientRect().height)}px`),
);

const route = useRoute();
watch(
  () => route.fullPath,
  () => (open.value = false),
);

function close() {
  if (!open.value) return;
  open.value = false;
  button.value?.focus();
}

/** Also the link of the current page closes the menu. */
function chosen(event: MouseEvent) {
  if ((event.target as Element).closest("a, button")) close();
}

/** Without a new target, the click outside decides. */
function focusLeft(event: FocusEvent) {
  if (event.relatedTarget && !inside(event.relatedTarget)) open.value = false;
}

function onKey(event: KeyboardEvent) {
  if (event.key === "Escape") close();
}

function onPointer(event: PointerEvent) {
  if (!inside(event.target)) open.value = false;
}

onMounted(() => {
  sizes.observe(box.value!);
  document.addEventListener("keydown", onKey);
  document.addEventListener("pointerdown", onPointer);
});
onUnmounted(() => {
  sizes.disconnect();
  // The sign-in pages have no bar.
  root.style.removeProperty("--topbar");
  document.removeEventListener("keydown", onKey);
  document.removeEventListener("pointerdown", onPointer);
});
</script>

<template>
  <div ref="box" class="topbar-box">
    <header class="topbar" @focusout="focusLeft">
      <RouterLink to="/" class="brand"><AppLogo />Archieve</RouterLink>
      <button
        ref="button"
        type="button"
        class="quiet menu-button"
        :aria-expanded="open"
        aria-controls="main-menu"
        :aria-label="wishCount && !open ? `Menü, ${wishLabel}` : undefined"
        @click="open = !open"
      >
        <MediaIcon :name="open ? 'close' : 'menu'" />Menü<span v-if="wishCount && !open" class="tag" aria-hidden="true">{{ wishCount }}</span>
      </button>
      <nav id="main-menu" ref="menu" :class="{ open }" @click="chosen">
        <div class="menu-group">
          <RouterLink to="/">Bibliothek</RouterLink>
          <RouterLink to="/wuensche" :aria-label="wishLabel">
            Wünsche<span v-if="wishCount" class="tag" aria-hidden="true">{{ wishCount }}</span>
          </RouterLink>
          <RouterLink v-if="!inClient" to="/installationen" :aria-label="installLabel">
            Installationen<span v-if="activeCount" class="tag" aria-hidden="true">{{ activeCount }}</span>
          </RouterLink>
        </div>
        <div v-if="manages" class="menu-group">
          <p class="menu-heading">Verwaltung</p>
          <RouterLink to="/nutzer">Nutzer</RouterLink>
          <RouterLink to="/zuordnung">Zuordnung</RouterLink>
          <RouterLink to="/ki">KI</RouterLink>
        </div>
        <div class="menu-group">
          <RouterLink v-if="!inClient" to="/windows-client">Client</RouterLink>
          <RouterLink v-if="inClient" to="/einstellungen">Einstellungen</RouterLink>
          <RouterLink to="/konto">{{ session.user?.name }}</RouterLink>
          <button class="quiet" :disabled="busy" @click="emit('signOut')">Abmelden</button>
        </div>
      </nav>
    </header>
  </div>
</template>
