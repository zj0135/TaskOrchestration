<script setup lang="ts">
withDefaults(
  defineProps<{
    tone?: 'success' | 'warning' | 'danger' | 'neutral' | 'info'
  }>(),
  { tone: 'neutral' },
)
</script>
<template>
  <span class="badge" :class="tone">
    <span class="badge-dot" aria-hidden="true" />
    <slot />
  </span>
</template>
