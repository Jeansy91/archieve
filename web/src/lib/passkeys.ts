import { ApiError } from "./api";

/** Null if passkeys work here, otherwise why not. */
export function passkeyProblem(): string | null {
  if (!window.isSecureContext) return "Passkeys gehen nur über HTTPS. Diese Seite ist über HTTP geöffnet.";
  // IPv6 addresses come in brackets.
  if (/^(\d+\.){3}\d+$|^\[/.test(location.hostname))
    return "Passkeys brauchen einen Namen in der Adresse, zum Beispiel archieve.example.com. Mit einer IP-Adresse gehen sie nicht.";
  if (!window.PublicKeyCredential) return "Dein Browser kann keine Passkeys.";
  return null;
}

// Converted by hand: older browsers and some password managers lack or break parse…FromJSON() and toJSON().
const decode = (text: string) =>
  Uint8Array.from(atob(text.replace(/-/g, "+").replace(/_/g, "/")), (c) => c.charCodeAt(0));

const encode = (buffer: ArrayBuffer) =>
  btoa(String.fromCharCode(...new Uint8Array(buffer)))
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .replace(/=+$/, "");

const descriptors = (list: PublicKeyCredentialDescriptorJSON[] | undefined) =>
  list?.map((item) => ({ ...item, id: decode(item.id) })) as PublicKeyCredentialDescriptor[] | undefined;

/** Asks the browser, and turns every failure into a text for the user. */
async function ask(call: () => Promise<Credential | null>, cancelled: string, exists?: string) {
  let found: Credential | null;
  try {
    found = await call();
  } catch (e) {
    const kind = e instanceof DOMException ? e.name : "";
    const text =
      kind === "NotAllowedError" || kind === "AbortError"
        ? cancelled
        : kind === "InvalidStateError" && exists
          ? exists
          : "Mit dem Passkey hat etwas nicht geklappt. Bitte versuche es noch einmal.";
    // Status 0, so that nobody gets signed out.
    throw new ApiError(text, 0);
  }
  if (!found) throw new ApiError(cancelled, 0);
  return found as PublicKeyCredential;
}

const shared = (credential: PublicKeyCredential) => ({
  id: credential.id,
  rawId: encode(credential.rawId),
  type: credential.type,
  authenticatorAttachment: credential.authenticatorAttachment ?? undefined,
  clientExtensionResults: credential.getClientExtensionResults(),
});

export async function createPasskey(options: PublicKeyCredentialCreationOptionsJSON) {
  const publicKey = {
    ...options,
    challenge: decode(options.challenge),
    user: { ...options.user, id: decode(options.user.id) },
    excludeCredentials: descriptors(options.excludeCredentials),
  } as PublicKeyCredentialCreationOptions;
  const credential = await ask(
    () => navigator.credentials.create({ publicKey }),
    "Abgebrochen. Der Passkey wurde nicht angelegt.",
    "Auf diesem Gerät gibt es schon einen Passkey für dein Konto.",
  );
  const response = credential.response as AuthenticatorAttestationResponse;
  return {
    ...shared(credential),
    response: {
      clientDataJSON: encode(response.clientDataJSON),
      attestationObject: encode(response.attestationObject),
    },
  };
}

export async function getPasskey(options: PublicKeyCredentialRequestOptionsJSON) {
  const publicKey = {
    ...options,
    challenge: decode(options.challenge),
    allowCredentials: descriptors(options.allowCredentials),
  } as PublicKeyCredentialRequestOptions;
  const credential = await ask(
    () => navigator.credentials.get({ publicKey }),
    "Abgebrochen oder kein passender Passkey gefunden.",
  );
  const response = credential.response as AuthenticatorAssertionResponse;
  return {
    ...shared(credential),
    response: {
      clientDataJSON: encode(response.clientDataJSON),
      authenticatorData: encode(response.authenticatorData),
      signature: encode(response.signature),
      userHandle: response.userHandle ? encode(response.userHandle) : undefined,
    },
  };
}
