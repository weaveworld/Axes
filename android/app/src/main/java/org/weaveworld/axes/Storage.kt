package org.weaveworld.axes

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import androidx.room.Dao
import androidx.room.Database
import androidx.room.ColumnInfo
import androidx.room.Entity
import androidx.room.Index
import androidx.room.Insert
import androidx.room.OnConflictStrategy
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.RoomDatabase
import androidx.room.migration.Migration
import androidx.sqlite.db.SupportSQLiteDatabase
import kotlinx.coroutines.flow.Flow
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

@Entity(tableName = "connections")
data class Connection(@PrimaryKey val id: String, val name: String, val url: String, val username: String,
    val paused: Boolean = false, val error: String? = null, val lastSync: Long = 0)

@Entity(tableName = "documents", indices = [Index(value = ["connectionId", "path"], unique = true)])
data class Document(@PrimaryKey val id: String, val connectionId: String, val path: String, val directory: Boolean,
    val etag: String? = null, val size: Long = 0, val modified: Long = 0, val remote: Boolean = true,
    val cached: Boolean = false, val pinned: Boolean = false, val dirty: Boolean = false, val stale: Boolean = false,
    val contentEtag: String? = null, val contentHash: String? = null, val accessed: Long = 0, val error: String? = null,
    val localModified: Long? = null) {
    val name: String get() = path.substringAfterLast('/')
    val parent: String get() = path.substringBeforeLast('/', "")
}

@Entity(tableName = "collections", primaryKeys = ["connectionId", "path"])
data class CollectionState(val connectionId: String, val path: String, val token: String?)

@Entity(tableName = "operations")
data class Operation(@PrimaryKey val id: String, val documentId: String, val connectionId: String,
    val kind: String, val path: String, val payload: String? = null, val baseEtag: String? = null,
    val baseHash: String? = null, val destination: String? = null, val error: String? = null,
    val created: Long = System.currentTimeMillis(), val source: String? = null,
    @ColumnInfo(defaultValue = "0") val attempts: Int = 0, val nextAttempt: Long? = null,
    val failedRevision: String? = null, @ColumnInfo(defaultValue = "0") val reviewRequired: Boolean = false,
    @ColumnInfo(defaultValue = "0") val deletionApproved: Boolean = false) {
    val automaticRetryAt: Long? get() = nextAttempt.takeUnless {
        kind == "UPLOAD_VERIFY" || reviewRequired && !deletionApproved
    }
}

@Entity(tableName = "events")
data class Event(@PrimaryKey(autoGenerate = true) val id: Long = 0, val time: Long = System.currentTimeMillis(),
    val connectionId: String, val message: String, val error: Boolean = false)

@Dao
interface AxesDao {
    @Query("SELECT * FROM connections ORDER BY name") fun observeConnections(): Flow<List<Connection>>
    @Query("SELECT * FROM documents WHERE connectionId=:connectionId AND substr(path,1,length(:prefix))=:prefix " +
        "AND instr(substr(path,length(:prefix)+1),'/')=0 ORDER BY path")
    fun observeChildren(connectionId: String, prefix: String): Flow<List<Document>>
    @Query("SELECT * FROM documents WHERE connectionId=:connectionId AND NOT directory AND (cached OR dirty) ORDER BY path")
    fun observeOffline(connectionId: String): Flow<List<Document>>
    @Query("SELECT * FROM operations WHERE connectionId=:connectionId ORDER BY created")
    fun observeOperations(connectionId: String): Flow<List<Operation>>
    @Query("SELECT * FROM events ORDER BY id DESC LIMIT 200") fun observeEvents(): Flow<List<Event>>
    @Query("SELECT * FROM connections ORDER BY name") fun connections(): List<Connection>
    @Query("SELECT * FROM connections WHERE id=:id") fun connection(id: String): Connection?
    @Query("UPDATE connections SET paused=NOT paused WHERE id=:id") fun togglePause(id: String)
    @Query("UPDATE connections SET name=:name, username=:username, error=NULL WHERE id=:id")
    fun configure(id: String, name: String, username: String)
    @Query("UPDATE connections SET error=NULL, lastSync=:time WHERE id=:id AND NOT paused") fun synced(id: String, time: Long)
    @Query("UPDATE connections SET error=:error WHERE id=:id") fun syncFailed(id: String, error: String?)
    @Query("SELECT * FROM documents WHERE id=:id") fun document(id: String): Document?
    @Query("SELECT * FROM documents WHERE connectionId=:connectionId AND path=:path") fun documentAt(connectionId: String, path: String): Document?
    @Query("SELECT * FROM documents WHERE connectionId=:connectionId") fun documents(connectionId: String): List<Document>
    @Query("SELECT * FROM documents WHERE connectionId=:connectionId AND substr(path,1,length(:prefix))=:prefix " +
        "AND instr(substr(path,length(:prefix)+1),'/')=0 ORDER BY path")
    fun children(connectionId: String, prefix: String): List<Document>
    @Query("SELECT * FROM documents WHERE connectionId=:connectionId AND " +
        "(path=:path OR substr(path,1,length(:path)+1)=:path||'/')")
    fun subtree(connectionId: String, path: String): List<Document>
    @Query("SELECT * FROM documents WHERE cached AND NOT pinned AND NOT dirty AND remote ORDER BY accessed")
    fun evictionCandidates(): List<Document>
    @Query("SELECT d.* FROM documents d INNER JOIN collections c ON d.connectionId=c.connectionId AND d.path=c.path")
    fun loadedFolders(): List<Document>
    @Query("UPDATE documents SET accessed=:time WHERE id=:id") fun accessed(id: String, time: Long)
    @Query("SELECT * FROM collections WHERE connectionId=:connectionId") fun collections(connectionId: String): List<CollectionState>
    @Query("SELECT * FROM collections WHERE connectionId=:connectionId AND path=:path") fun collection(connectionId: String, path: String): CollectionState?
    @Query("SELECT * FROM operations WHERE connectionId=:connectionId ORDER BY created, length(path), id") fun operations(connectionId: String): List<Operation>
    @Query("SELECT * FROM operations WHERE documentId=:id ORDER BY created, id") fun documentOperations(id: String): List<Operation>
    @Query("SELECT * FROM operations WHERE id=:id") fun operation(id: String): Operation?
    @Insert(onConflict = OnConflictStrategy.REPLACE) fun put(connection: Connection)
    @Insert(onConflict = OnConflictStrategy.REPLACE) fun put(document: Document)
    @Insert(onConflict = OnConflictStrategy.REPLACE) fun put(collection: CollectionState)
    @Insert(onConflict = OnConflictStrategy.REPLACE) fun put(operation: Operation)
    @Insert fun put(event: Event)
    @Query("DELETE FROM operations WHERE id=:id") fun removeOperation(id: String)
    @Query("DELETE FROM documents WHERE id=:id") fun removeDocument(id: String)
    @Query("DELETE FROM connections WHERE id=:id") fun removeConnection(id: String)
    @Query("DELETE FROM collections WHERE connectionId=:id AND (path=:path OR substr(path,1,length(:path)+1)=:path||'/')")
    fun removeCollectionTree(id: String, path: String)
    @Query("DELETE FROM collections WHERE connectionId=:id") fun removeCollections(id: String)
    @Query("DELETE FROM events WHERE connectionId=:id") fun removeEvents(id: String)
    @Query("DELETE FROM events WHERE id NOT IN (SELECT id FROM events ORDER BY id DESC LIMIT 200)") fun trimEvents()
}

@Database(entities = [Connection::class, Document::class, CollectionState::class, Operation::class, Event::class], version = 4)
abstract class AxesDatabase : RoomDatabase() {
    abstract fun dao(): AxesDao
    companion object {
        // A nullable source keeps existing payload-only queue rows valid throughout the upgrade.
        val migration1To2 = object : Migration(1, 2) {
            override fun migrate(db: SupportSQLiteDatabase) { db.execSQL("ALTER TABLE operations ADD COLUMN source TEXT") }
        }
        val migration2To3 = object : Migration(2, 3) {
            // Unknown date history is seeded after reconciliation; existing pending sources remain unchanged.
            override fun migrate(db: SupportSQLiteDatabase) { db.execSQL("ALTER TABLE documents ADD COLUMN localModified INTEGER") }
        }
        val migration3To4 = object : Migration(3, 4) {
            override fun migrate(db: SupportSQLiteDatabase) {
                // Queue rows, sources and snapshots keep their identities throughout this additive migration.
                db.execSQL("ALTER TABLE operations ADD COLUMN attempts INTEGER NOT NULL DEFAULT 0")
                db.execSQL("ALTER TABLE operations ADD COLUMN nextAttempt INTEGER")
                db.execSQL("ALTER TABLE operations ADD COLUMN failedRevision TEXT")
                db.execSQL("ALTER TABLE operations ADD COLUMN reviewRequired INTEGER NOT NULL DEFAULT 0")
                db.execSQL("ALTER TABLE operations ADD COLUMN deletionApproved INTEGER NOT NULL DEFAULT 0")
            }
        }
    }
}

/** Only ciphertext lives in preferences. Android Keystore holds the non-exportable encryption key. */
class CredentialVault(context: Context) {
    private val preferences = context.getSharedPreferences("credentials", Context.MODE_PRIVATE)
    private val key: SecretKey
        get() {
            val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            return (store.getKey("axes.credentials", null) as? SecretKey) ?: KeyGenerator.getInstance("AES", "AndroidKeyStore").apply {
                init(KeyGenParameterSpec.Builder("axes.credentials", KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
            }.generateKey()
        }

    @Synchronized fun save(id: String, password: String) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key) }
        val encrypted = cipher.doFinal(password.toByteArray(Charsets.UTF_8))
        check(preferences.edit().putString(id, Base64.encodeToString(cipher.iv + encrypted, Base64.NO_WRAP)).commit())
    }

    @Synchronized fun password(id: String): String {
        val encrypted = preferences.getString(id, null) ?: return ""
        val bytes = Base64.decode(encrypted, Base64.NO_WRAP)
        return Cipher.getInstance("AES/GCM/NoPadding").apply {
            init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, bytes.copyOfRange(0, 12)))
        }.doFinal(bytes.copyOfRange(12, bytes.size)).toString(Charsets.UTF_8)
    }

    fun remove(id: String) { preferences.edit().remove(id).apply() }
}
