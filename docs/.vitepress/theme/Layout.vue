<script setup>
import DefaultTheme from 'vitepress/theme'

const { Layout } = DefaultTheme
</script>

<template>
  <Layout>
    <template #home-hero-actions-after>
      <a
        class="mb-downloads"
        href="https://github.com/warreth/melodybridge/pkgs/container/melodybridge"
        target="_blank"
        rel="noreferrer"
      >
        <img
          src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fipitio.github.io%2Fbackage%2Fwarreth%2Fmelodybridge%2Fmelodybridge.json&query=%24.downloads&label=Total%20Downloads&color=blue"
          alt="Total Docker downloads"
          loading="lazy"
        >
        <img
          src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fipitio.github.io%2Fbackage%2Fwarreth%2Fmelodybridge%2Fmelodybridge.json&query=%24.downloads_day&label=Daily%20Downloads&color=teal"
          alt="Daily Docker downloads"
          loading="lazy"
        >
      </a>
    </template>
  </Layout>
</template>
