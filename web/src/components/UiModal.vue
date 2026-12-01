<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue'

const props = withDefaults(
  defineProps<{
    open: boolean
    title?: string
    eyebrow?: string
    subtitle?: string
    size?: 'sm' | 'md' | 'lg' | 'xl'
    closeOnBackdrop?: boolean
    zIndex?: number
  }>(),
  {
    title: '',
    eyebrow: '',
    subtitle: '',
    size: 'md',
    closeOnBackdrop: true,
    zIndex: 100,
  },
)

const emit = defineEmits<{
  close: []
}>()

const backdropRef = ref<HTMLElement | null>(null)

function onKeyDown(e: KeyboardEvent) {
  if (!props.open || e.key !== 'Escape') return
  const dialogs = document.querySelectorAll('[role="dialog"]')
  if (dialogs.length > 0 && dialogs[dialogs.length - 1] !== backdropRef.value) {
    return
  }
  e.stopPropagation()
  emit('close')
}

watch(
  () => props.open,
  (isOpen) => {
    if (typeof document === 'undefined') return
    document.body.style.overflow = isOpen ? 'hidden' : ''
  },
)

onMounted(() => window.addEventListener('keydown', onKeyDown))
onUnmounted(() => {
  window.removeEventListener('keydown', onKeyDown)
  if (typeof document !== 'undefined') document.body.style.overflow = ''
})
</script>

<template>
  <Teleport to="body">
    <Transition name="modal-kinetic">
      <div
        v-if="open"
        ref="backdropRef"
        class="ui-modal-backdrop"
        :style="{ zIndex }"
        role="dialog"
        aria-modal="true"
        @click.self="closeOnBackdrop && emit('close')"
      >
        <div class="ui-modal-shell" :class="`ui-modal-${size}`">
          <div class="ui-modal-glow" aria-hidden="true" />
          <header v-if="title || eyebrow || $slots.header" class="ui-modal-head">
            <div class="ui-modal-head-copy">
              <span v-if="eyebrow" class="ui-modal-eyebrow mono">{{ eyebrow }}</span>
              <slot name="header">
                <h3 v-if="title" class="ui-modal-title">{{ title }}</h3>
                <p v-if="subtitle" class="ui-modal-subtitle">{{ subtitle }}</p>
              </slot>
            </div>
            <button
              type="button"
              class="ui-modal-close"
              aria-label="关闭弹窗"
              @click="emit('close')"
            >
              <svg width="16" height="16" viewBox="0 0 16 16" fill="none">
                <path
                  d="M3.5 3.5L12.5 12.5M12.5 3.5L3.5 12.5"
                  stroke="currentColor"
                  stroke-width="1.6"
                  stroke-linecap="round"
                />
              </svg>
            </button>
          </header>
          <div class="ui-modal-body">
            <slot />
          </div>
          <footer v-if="$slots.footer" class="ui-modal-foot">
            <slot name="footer" />
          </footer>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>
