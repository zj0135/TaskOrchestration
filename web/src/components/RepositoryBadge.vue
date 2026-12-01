<script setup lang="ts">
import type { RepositoryType } from '../api/contracts.generated'
defineProps<{ type: RepositoryType }>()
</script>
<template>
  <span class="badge repo-badge" :class="type === 'Git' ? 'git' : 'info'">
    {{ type === 'Git' ? 'GIT' : 'SVN' }}
  </span>
</template>
