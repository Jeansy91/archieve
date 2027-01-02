<script setup lang="ts">
import ShopIcon, { hasShopIcon } from "./ShopIcon.vue";
import type { MatchLink } from "./lib/api";
import { shopName } from "./lib/matching";

/** The entries of a game as icons of their platforms, each leading to its entry. */
defineProps<{ links: MatchLink[] }>();

const entries = (links: MatchLink[]) =>
  links.map((link) => {
    const shop = shopName(link.source) ?? "";
    return {
      ...link,
      shop,
      icon: hasShopIcon(shop),
      text: shop || link.name || "Eintrag",
      tip: link.name ? `${shop}: ${link.name}` : shop,
      label: link.name ? `${link.name} bei ${shop} ansehen` : shop,
    };
  });
</script>

<template>
  <span class="shop-links">
    <template v-for="e in entries(links)" :key="e.source">
      <!-- The tooltip sits inside the link, so that screen readers do not read the name twice. -->
      <a v-if="e.icon && e.address" class="shop-link" :href="e.address" :aria-label="e.label" target="_blank" rel="noopener noreferrer">
        <span :title="e.tip"><ShopIcon :name="e.shop" /></span>
      </a>
      <span v-else-if="e.icon" class="shop-link" role="img" :aria-label="e.tip">
        <span :title="e.tip"><ShopIcon :name="e.shop" /></span>
      </span>
      <a v-else-if="e.address" :href="e.address" :title="e.name ?? undefined" target="_blank" rel="noopener noreferrer">{{ e.text }}</a>
      <span v-else :title="e.name ?? undefined">{{ e.text }}</span>
    </template>
  </span>
</template>
