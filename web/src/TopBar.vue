<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from "vue";
import { useRoute } from "vue-router";
import AccountMenu from "./AccountMenu.vue";
import AppLogo from "./AppLogo.vue";
import MediaIcon from "./MediaIcon.vue";
import { inClient } from "./lib/client";
import { activeCount } from "./lib/installs";
import { renewal } from "./lib/renewal";
import { manages, session } from "./lib/session";
import { wishNews } from "./lib/wishes";

const emit = defineEmits<{ signOut: [] }>();

const route = useRoute();
const administering = computed(() => route.path.startsWith("/verwaltung"));

const newsText = (news: number) => (news === 1 ? "1 Neuigkeit" : `${news} Neuigkeiten`);
const waitingText = (waiting: number) => (waiting === 1 ? "1 Wunsch wartet auf dich" : `${waiting} Wünsche warten auf dich`);
const waiting = computed(() => (manages.value ? wishNews.waiting : 0));
const wishLabel = computed(() => (wishNews.news ? `Wünsche, ${newsText(wishNews.news)}` : undefined));
const adminLabel = computed(() => (waiting.value ? `Verwaltung, ${waitingText(waiting.value)}` : undefined));
const renewalText = "neue Version bereit";
const renewalReady = computed(() => (renewal.status?.state === "ready" ? 1 : 0));
const settingsLabel = computed(() => (renewalReady.value ? `Einstellungen, ${renewalText}` : undefined));
// What the menu button tells while the links are hidden.
const menuCount = computed(() => (administering.value ? 0 : wishNews.news + waiting.value + renewalReady.value));
const menuLabel = computed(() => {
  const parts = [wishNews.news && newsText(wishNews.news), waiting.value && waitingText(waiting.value), renewalReady.value && renewalText].filter(
    Boolean,
  );
  return menuCount.value ? ["Menü", ...parts].join(", ") : undefined;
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

watch(
  () => route.fullPath,
  () => (open.value = false),
);

function close() {
  if (!open.value) return;
  open.value = false;
  button.value?.focus();
}

/** The menu closes first, so that the focus comes back to its button after the dialog. */
function signOut() {
  close();
  emit("signOut");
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
      <RouterLink :to="administering ? '/verwaltung' : '/'" class="brand">
        <AppLogo />Archieve<template v-if="administering">&#32;Verwaltung</template>
      </RouterLink>
      <button
        ref="button"
        type="button"
        class="quiet menu-button"
        :aria-expanded="open"
        aria-controls="main-menu"
        :aria-label="open ? undefined : menuLabel"
        @click="open = !open"
      >
        <MediaIcon :name="open ? 'close' : 'menu'" />Menü<span v-if="menuCount && !open" class="tag" aria-hidden="true">{{ menuCount }}</span>
      </button>
      <nav id="main-menu" ref="menu" :class="{ open }" @click="chosen">
        <div v-if="administering" class="menu-group">
          <RouterLink to="/">Zur Bibliothek</RouterLink>
          <button class="quiet" @click="signOut">Abmelden</button>
        </div>
        <template v-else>
          <div class="menu-group">
            <RouterLink to="/">Bibliothek</RouterLink>
            <RouterLink to="/wuensche" :aria-label="wishLabel">
              Wünsche<span v-if="wishNews.news" class="tag" aria-hidden="true">{{ wishNews.news }}</span>
            </RouterLink>
            <RouterLink v-if="!inClient" to="/installationen" :aria-label="installLabel">
              Installationen<span v-if="activeCount" class="tag" aria-hidden="true">{{ activeCount }}</span>
            </RouterLink>
          </div>
          <div class="menu-group">
            <RouterLink v-if="!inClient" to="/windows-client">Client</RouterLink>
            <RouterLink v-if="inClient" to="/einstellungen" :aria-label="settingsLabel">
              Einstellungen<span v-if="renewalReady" class="tag" aria-hidden="true">{{ renewalReady }}</span>
            </RouterLink>
            <AccountMenu v-if="inClient" @sign-out="signOut" />
            <template v-else>
              <RouterLink to="/konto">{{ session.user?.name }}</RouterLink>
              <button class="quiet" @click="signOut">Abmelden</button>
            </template>
            <RouterLink v-if="manages" to="/verwaltung" class="button quiet admin-link" :aria-label="adminLabel">
              Verwaltung<span v-if="waiting" class="tag" aria-hidden="true">{{ waiting }}</span>
            </RouterLink>
          </div>
        </template>
      </nav>
    </header>
  </div>
</template>
