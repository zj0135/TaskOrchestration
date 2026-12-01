<script setup lang="ts">
import { computed } from 'vue'
import { useFeedback } from '../stores/feedback'
import UiModal from './UiModal.vue'

const feedback = useFeedback()

const confirmButtonClass = computed(() => {
  const tone = feedback.activeDialog?.tone
  if (tone === 'danger') return 'btn-danger'
  if (tone === 'warning') return 'btn-warning'
  return 'primary'
})
</script>

<template>
  <!-- Global Toast Stack -->
  <Teleport to="body">
    <div class="toast-dock" aria-live="polite" aria-atomic="false">
      <TransitionGroup name="toast-kinetic">
        <div
          v-for="toast in feedback.toasts"
          :key="toast.id"
          class="toast-card"
          :class="`toast-${toast.tone}`"
          role="status"
        >
          <div class="toast-accent" aria-hidden="true" />
          <div class="toast-icon" aria-hidden="true">
            <svg v-if="toast.tone === 'success'" width="18" height="18" viewBox="0 0 18 18" fill="none">
              <circle cx="9" cy="9" r="7.5" stroke="currentColor" stroke-width="1.5" />
              <path d="M5.7 9.2L7.9 11.4L12.5 6.8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
            <svg v-else-if="toast.tone === 'error'" width="18" height="18" viewBox="0 0 18 18" fill="none">
              <circle cx="9" cy="9" r="7.5" stroke="currentColor" stroke-width="1.5" />
              <path d="M9 5.5V9.5M9 12.4V12.6" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" />
            </svg>
            <svg v-else-if="toast.tone === 'warning'" width="18" height="18" viewBox="0 0 18 18" fill="none">
              <path d="M9 2.6L16 14.8H2L9 2.6Z" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" />
              <path d="M9 7V10.4M9 12.6V12.8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
            </svg>
            <svg v-else width="18" height="18" viewBox="0 0 18 18" fill="none">
              <circle cx="9" cy="9" r="7.5" stroke="currentColor" stroke-width="1.5" />
              <path d="M9 8.2V12.5M9 5.7V5.9" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
            </svg>
          </div>
          <div class="toast-copy">
            <strong v-if="toast.title" class="toast-title">{{ toast.title }}</strong>
            <p class="toast-message">{{ toast.message }}</p>
          </div>
          <button
            type="button"
            class="toast-dismiss"
            aria-label="关闭提示"
            @click="feedback.dismissToast(toast.id)"
          >
            ×
          </button>
          <div
            v-if="toast.duration > 0"
            class="toast-progress"
            :style="{ animationDuration: `${toast.duration}ms` }"
          />
        </div>
      </TransitionGroup>
    </div>
  </Teleport>

  <!-- Global Confirm / Alert Modal -->
  <UiModal
    :open="Boolean(feedback.activeDialog)"
    :title="feedback.activeDialog?.title || ''"
    size="sm"
    :z-index="140"
    @close="feedback.resolveDialog(false)"
  >
    <div v-if="feedback.activeDialog" class="confirm-dialog-body">
      <div class="confirm-dialog-badge" :class="`tone-${feedback.activeDialog.tone}`">
        <span class="confirm-pulse" />
        <span>{{
          feedback.activeDialog.tone === 'danger'
            ? '高风险操作确认'
            : feedback.activeDialog.tone === 'warning'
              ? '变更确认'
              : '操作提示'
        }}</span>
      </div>
      <p class="confirm-dialog-message">{{ feedback.activeDialog.message }}</p>
      <p v-if="feedback.activeDialog.detail" class="confirm-dialog-detail mono">
        {{ feedback.activeDialog.detail }}
      </p>
    </div>
    <template #footer>
      <button
        v-if="feedback.activeDialog?.mode === 'confirm'"
        type="button"
        class="secondary"
        @click="feedback.resolveDialog(false)"
      >
        {{ feedback.activeDialog.cancelText }}
      </button>
      <button
        type="button"
        :class="confirmButtonClass"
        autofocus
        @click="feedback.resolveDialog(true)"
      >
        {{ feedback.activeDialog?.confirmText || '确认' }}
      </button>
    </template>
  </UiModal>
</template>
