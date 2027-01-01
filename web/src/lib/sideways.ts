import { onActivated, onBeforeUnmount, onUpdated, ref, watch, type Ref } from "vue";

/**
 * A row that scrolls sideways: whether there is more before or after what is visible, and turning by a page.
 * `beside` is whatever shares the line of the row only while it overflows, such as the arrows.
 * `measured` is called whenever the row was looked at again.
 */
export function useSideways(scroller: Ref<HTMLElement | null>, beside?: Ref<HTMLElement | null>, measured?: () => void) {
  const before = ref(false);
  const after = ref(false);
  const overflow = ref(false);

  function update() {
    // Without a width nobody is looking: the page is kept in the background.
    if (!scroller.value?.clientWidth) return;
    const { scrollLeft, clientWidth, scrollWidth } = scroller.value;
    before.value = scrollLeft > 1;
    after.value = scrollLeft + clientWidth < scrollWidth - 1;
    // The question is whether the row would fit without its neighbour. Otherwise the arrows could call for themselves.
    overflow.value = scrollWidth - clientWidth > (beside?.value?.offsetWidth || 1);
    measured?.();
  }
  const observer = new ResizeObserver(update);
  watch(
    scroller,
    (element) => {
      observer.disconnect();
      if (element) observer.observe(element);
      else before.value = after.value = overflow.value = false;
    },
    { flush: "post" },
  );
  // Other content does not change the size of the row itself, and neither does a font that arrives late.
  onUpdated(update);
  onActivated(update);
  document.fonts.addEventListener("loadingdone", update);
  onBeforeUnmount(() => {
    observer.disconnect();
    document.fonts.removeEventListener("loadingdone", update);
  });

  // A little less than what is visible, so that the eye finds its place again.
  const turn = (direction: number) => scroller.value?.scrollBy({ left: direction * scroller.value.clientWidth * 0.85 });

  return { before, after, overflow, update, turn };
}
