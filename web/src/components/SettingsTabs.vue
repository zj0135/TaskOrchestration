<template>
  <nav class="settings-tabs" aria-label="系统配置分类">
    <RouterLink to="/settings/projects" class="settings-tab-link">
      <span class="tab-idx mono">01</span>
      <span>项目配置</span>
    </RouterLink>
    <RouterLink to="/settings/agents" class="settings-tab-link">
      <span class="tab-idx mono">02</span>
      <span>Agent 配置</span>
    </RouterLink>
    <RouterLink to="/settings/runtime" class="settings-tab-link">
      <span class="tab-idx mono">03</span>
      <span>运行设置</span>
    </RouterLink>
  </nav>
</template>
