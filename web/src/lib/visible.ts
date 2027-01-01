import { onBeforeUnmount, onMounted, ref, type Ref } from "vue";

/** Turns true as soon as the element comes near the visible part of the page, and stays so. */
export function useVisible(element: Ref<HTMLElement | null>) {
  const visible = ref(false);
  const observer = new IntersectionObserver(
    (entries) => {
      if (!entries.some((e) => e.isIntersecting)) return;
      visible.value = true;
      observer.disconnect();
    },
    { rootMargin: "200px" },
  );
  onMounted(() => element.value && observer.observe(element.value));
  onBeforeUnmount(() => observer.disconnect());
  return visible;
}
