<script setup lang="ts">
import { computed, onMounted, ref, useId, useTemplateRef, watch } from "vue";
import { encode } from "uqr";
import ModalDialog from "./ModalDialog.vue";
import StatusNote from "./StatusNote.vue";
import { useAction } from "./lib/action";
import { api, type TwoFactorSecret } from "./lib/api";
import { session } from "./lib/session";

const props = defineProps<{
  mode: "setup" | "renew" | "disable";
  /** For `setup`. */
  secret?: TwoFactorSecret | undefined;
}>();
const emit = defineEmits<{ close: []; changed: [enabled: boolean] }>();

// A soft hyphen, as the long word does not fit a heading on a narrow phone.
const recoveryTitle = "Wiederherstellungs\u00adcodes";
const texts = {
  setup: { title: "Zwei-Faktor-Anmeldung einrichten", button: "Einschalten" },
  renew: { title: `Neue ${recoveryTitle}`, button: "Codes erstellen" },
  disable: { title: "Zwei-Faktor-Anmeldung ausschalten", button: "Ausschalten" },
};

const { busy, error, run } = useAction();
const form = useId();
const password = ref("");
const code = ref("");
/** Once there are codes, they are all the dialog shows. */
const codes = ref<string[]>();
const list = useTemplateRef("list");
const appLink = useTemplateRef("appLink");
const copied = ref<"copied" | "selected">();

// Dark modules as one path, with the quiet zone that scanners need around it.
const qr = computed(() => {
  if (!props.secret) return;
  const { data, size } = encode(props.secret.uri, { border: 4 });
  const path = data.flatMap((row, y) => row.map((dark, x) => (dark ? `M${x} ${y}h1v1h-1z` : ""))).join("");
  return { size, path };
});
const grouped = computed(() => props.secret?.secret.match(/.{1,4}/g)?.join(" "));

// On a phone, the app is on the same device, and a focused field would scroll past the way to it.
onMounted(() => {
  if (matchMedia("(pointer: coarse)").matches) appLink.value?.focus();
});

// Not a button: a second Enter would close the dialog before the codes were read.
watch(codes, () => list.value?.focus(), { flush: "post" });

const submit = () =>
  run(async () => {
    const given = /^[\d\s]+$/.test(code.value) ? code.value.replace(/\s/g, "") : code.value.trim();
    if (props.mode === "disable") {
      await api.disableTwoFactor(password.value, given);
      emit("changed", false);
      emit("close");
      return;
    }
    const result =
      props.mode === "setup"
        ? await api.enableTwoFactor(password.value, props.secret!.secret, given)
        : await api.newRecoveryCodes(password.value, given);
    codes.value = result.recoveryCodes;
    password.value = code.value = "";
    emit("changed", true);
  });

async function copy() {
  // Browsers only offer the clipboard over HTTPS. Without it, the codes are selected to be copied by hand.
  try {
    await navigator.clipboard.writeText(codes.value!.join("\n"));
    copied.value = "copied";
  } catch {
    getSelection()?.selectAllChildren(list.value!);
    copied.value = "selected";
  }
}

function save() {
  const text = [`Wiederherstellungscodes für Archieve (${session.user?.name})`, "Jeder Code funktioniert nur einmal.", "", ...codes.value!, ""];
  const address = URL.createObjectURL(new Blob([text.join("\r\n")], { type: "text/plain" }));
  const link = document.createElement("a");
  link.href = address;
  link.download = "archieve-wiederherstellungscodes.txt";
  link.click();
  setTimeout(() => URL.revokeObjectURL(address), 1000);
}
</script>

<template>
  <ModalDialog
    :title="codes ? recoveryTitle : texts[mode].title"
    :busy="busy"
    :sticky="!!codes"
    @close="emit('close')"
  >
    <template v-if="codes">
      <p>
        Bewahre diese Codes gut auf: Sie werden nur jetzt angezeigt. Wenn dein Handy weg ist, meldest du dich damit an. Jeder
        Code funktioniert nur einmal.
      </p>
      <ul ref="list" class="recovery-codes" tabindex="-1" aria-label="Wiederherstellungscodes">
        <li v-for="item in codes" :key="item">{{ item }}</li>
      </ul>
      <div class="actions">
        <button type="button" class="quiet" @click="copy">Kopieren</button>
        <button type="button" class="quiet" @click="save">Als Datei speichern</button>
      </div>
      <StatusNote v-if="copied === 'copied'" kind="success">Die Codes sind kopiert.</StatusNote>
      <StatusNote v-if="copied === 'selected'" kind="problem">Die Codes sind markiert. Kopiere sie jetzt von Hand.</StatusNote>
    </template>
    <template v-else>
      <template v-if="mode === 'setup' && secret && qr">
        <p>Scanne den QR-Code mit deiner Authenticator-App und gib dann den Code ein, den sie anzeigt.</p>
        <svg class="qr" :viewBox="`0 0 ${qr.size} ${qr.size}`" shape-rendering="crispEdges" role="img" aria-label="QR-Code für die Authenticator-App">
          <path :d="qr.path" />
        </svg>
        <div>
          <small>Oder tippe diesen Schlüssel in der App ein:</small>
          <div class="secret">{{ grouped }}</div>
          <a ref="appLink" class="app-link" :href="secret.uri">In der App auf diesem Gerät öffnen</a>
        </div>
      </template>
      <p v-else-if="mode === 'renew'">Deine bisherigen Wiederherstellungscodes gelten dann nicht mehr.</p>
      <p v-else>Danach reicht zum Anmelden wieder dein Passwort.</p>
      <form :id="form" @submit.prevent="submit">
        <label v-if="mode === 'setup'">
          Code aus der App
          <input v-model="code" autocomplete="one-time-code" inputmode="numeric" required />
        </label>
        <label>
          Dein Passwort
          <input v-model="password" type="password" autocomplete="current-password" required />
        </label>
        <label v-if="mode !== 'setup'">
          Code
          <input v-model="code" autocomplete="one-time-code" spellcheck="false" autocapitalize="off" required />
          <small>Aus der Authenticator-App oder ein Wiederherstellungscode</small>
        </label>
      </form>
      <p v-if="mode === 'setup'"><small>Geräte, die schon angemeldet sind, bleiben angemeldet.</small></p>
      <StatusNote v-if="error" kind="error">{{ error }}</StatusNote>
    </template>

    <template #actions>
      <button v-if="codes" @click="emit('close')">Ich habe sie gespeichert</button>
      <template v-else>
        <button type="button" class="quiet" :disabled="busy" @click="emit('close')">Abbrechen</button>
        <button type="submit" :form="form" :disabled="busy">{{ texts[mode].button }}</button>
      </template>
    </template>
  </ModalDialog>
</template>
