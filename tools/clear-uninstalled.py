import store, sqlite3
c = sqlite3.connect(store.DB_PATH)
c.execute("UPDATE devices SET uninstalled_at=NULL")
c.execute("DELETE FROM reports WHERE kind='uninstalled'")
c.commit()
print("cleared")