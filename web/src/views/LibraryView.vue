<template>
  <main class="library">
    <h1>Bibliothek</h1>
    <div class="strips">
      <section>
        <div class="fold">
          <div>
            <h2>Hier ist noch nichts</h2>
            <p>Der Import von Spielen kommt mit der nächsten Etappe.</p>
          </div>
        </div>
      </section>
      <div v-for="n in 10" :key="n" />
    </div>
  </main>
</template>
