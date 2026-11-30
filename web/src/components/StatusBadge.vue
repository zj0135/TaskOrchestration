<script setup lang="ts">
withDefaults(
  defineProps<{
    tone?: 'success' | 'warning' | 'danger' | 'neutral' | 'info'
  }>(),
  { tone: 'neutral' },
)
</script>
<template>
  <span class="badge" :class="tone"><slot /></span>
</template>
